using System.Diagnostics;
using System.Text.RegularExpressions;
using HeraldHelper.Application.Contracts;
using HeraldHelper.Application.Models;
using HeraldHelper.Domain.Enums;
using HeraldHelper.Domain.Models;

namespace HeraldHelper.Application.Services;

public sealed class GameLoopOrchestrator : IDisposable
{
    private static readonly TimeSpan FailedLookupRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IncompleteProfileRefreshDelay = TimeSpan.FromSeconds(30);
    /// Floor between consecutive herald API bursts — rapid tab-targeting
    /// otherwise fires a lookup per target and the shard herald 429s.
    private static readonly TimeSpan MinApiCallInterval = TimeSpan.FromMilliseconds(500);
    /// Per-name backoff after a failed lookup, keyed by HTTP status: a 400
    /// means the name itself is unresolvable (decorations, typos) so it backs
    /// off far longer than a transient 429.
    private static readonly TimeSpan BadRequestBackoff = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RateLimitBackoff = TimeSpan.FromSeconds(30);
    /// summary_target polls lag chat 'You target' lines by a cycle — a stale
    /// emit right after a real switch must not flip the target back.
    private static readonly TimeSpan AdapterTargetLagWindow = TimeSpan.FromSeconds(3);
    /// A swing deflection retracts a fresh style timer only while the two
    /// lines belong to the same combat event — under any realistic weapon
    /// speed, so an unrelated auto-swing "You miss" can't kill an immunity.
    private static readonly TimeSpan SwingPairWindow = TimeSpan.FromSeconds(1);
    private readonly IChatCaptureService _chatCaptureService;
    private readonly IChatEventParser _chatEventParser;
    private readonly ICastSpellCatalog _castSpellCatalog;
    private readonly IHeraldClientFactory _heraldClientFactory;
    private readonly ICcImmunityTracker _ccImmunityTracker;
    private readonly IOverlayRenderer _overlayRenderer;
    private readonly IResponseDiagnostics? _diagnostics;
    private readonly IReadOnlyList<OcrWatchRegion> _ocrWatchRegions;
    private readonly List<IHeraldProfileUpdateSource> _profileUpdateSources = [];
    private TargetProfile? _lastTarget;
    private string? _currentTargetName;
    private ShardType _currentTargetShard;
    private TargetMembership _currentTargetMembership = TargetMembership.Unknown;
    private DateTimeOffset _lastLookupAtUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastLookupStartedAtUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _nextTargetLookupAtUtc = DateTimeOffset.MinValue;
    private Task<TargetLookupResult>? _targetLookupTask;
    private CancellationTokenSource? _targetLookupCts;
    private long _targetGeneration;
    // Shard-scoped: a mob named "Bob" on Eden must not suppress a player
    // "Bob" lookup on another shard for the rest of the session.
    private readonly HashSet<string> _knownNonPlayerTargets = new(StringComparer.OrdinalIgnoreCase);
    // Per-name lookup backoff: shard:name -> don't query before this time.
    // Stops tab-targeting the same failing name from storming the herald.
    private readonly Dictionary<string, DateTimeOffset> _failedLookups = new(StringComparer.OrdinalIgnoreCase);
    /// Synthetic-time stamp of the last dispatched lookup — throttles bursts.
    private DateTimeOffset _lastLookupStartUtc = DateTimeOffset.MinValue;
    private static string NonPlayerKey(ShardType shard, string name) => $"{shard}:{name.Trim()}";
    private readonly Dictionary<string, DateTimeOffset> _lastMeleeStyleHitAtUtc = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastParsedTargetAtUtc = DateTimeOffset.MinValue;
    private readonly VisibleEventTracker _targetEventTracker = new();
    // Cast starts can leave the OCR viewport and reappear as ordinal 1 on the
    // next cast. One missing frame is enough to allow the same cast again.
    private readonly VisibleEventTracker _castEventTracker = new(missingFramesBeforeReset: 1);
    private readonly VisibleEventTracker _abilityEventTracker = new();
    private readonly VisibleEventTracker _selfCcTracker = new();
    private readonly VisibleEventTracker _selfCcExpireTracker = new();
    private readonly VisibleEventTracker _broadcastCcTracker = new();
    private readonly Dictionary<string, (ControlEffectType Effect, DateTimeOffset UntilUtc)> _broadcastCc =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly VisibleEventTracker _incomingAttackTracker = new();
    private readonly VisibleEventTracker _lifeEventTracker = new();
    private readonly VisibleEventTracker _realmAbilityTracker = new();
    private readonly VisibleEventTracker _negationEventTracker = new();
    private SelfCcState? _selfCc;
    private bool _selfCcFromIcon;
    private readonly ICcIconIndex? _ccIconIndex;
    private readonly ICcSpellIndex? _ccSpellIndex;
    // A completed cast of a known CC spell — consumed by the next broadcast
    // apply line so the timer gets the real server duration, not a guess.
    private PendingCcCast? _pendingCcCast;
    private readonly Dictionary<string, PeelEntry> _attackers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RealmAbilityActivation> _realmAbilityUses = [];
    private readonly Dictionary<string, CooldownEntry> _spellCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _castInterruptedUntil;
    private readonly object _targetLock = new();
    private readonly string? _activeCharacterClass;
    private readonly int? _activeCharacterLevel;
    private readonly string _activeCharacterName;
    private readonly Action<CharacterStatsSnapshot>? _saveCharacterStats;
    private readonly bool _dynamicCastSpeed;
    private readonly bool _estimatedSpellDamage;
    private CharacterStatsSnapshot? _activeCharacterStats;
    private string? _pendingStatsKey;
    private int _pendingStatsObservations;
    private readonly IOcrReplaySink? _ocrReplaySink;
    private readonly ITargetProfileCache? _targetProfileCache;
    private readonly IOnlineSyncService? _onlineSync;
    private readonly IAdapterValueSource? _adapterValueSource;
    private readonly IAlertSound? _alertSound;
    private readonly IReadOnlyDictionary<string, int> _realmAbilityCooldowns;
    private CastBarState? _activeCast;

    public GameLoopOrchestrator(
        IChatCaptureService chatCaptureService,
        IChatEventParser chatEventParser,
        ICastSpellCatalog castSpellCatalog,
        IHeraldClientFactory heraldClientFactory,
        ICcImmunityTracker ccImmunityTracker,
        IOverlayRenderer overlayRenderer,
        IReadOnlyList<OcrWatchRegion>? ocrWatchRegions = null,
        IResponseDiagnostics? diagnostics = null,
        string? activeCharacterClass = null,
        int? activeCharacterLevel = null,
        string? activeCharacterName = null,
        Func<CharacterStatsSnapshot?>? loadCharacterStats = null,
        Action<CharacterStatsSnapshot>? saveCharacterStats = null,
        bool dynamicCastSpeed = false,
        bool estimatedSpellDamage = false,
        IOcrReplaySink? ocrReplaySink = null,
        ITargetProfileCache? targetProfileCache = null,
        IOnlineSyncService? onlineSync = null,
        IAdapterValueSource? adapterValueSource = null,
        IAlertSound? alertSound = null,
        IReadOnlyDictionary<string, int>? realmAbilityCooldowns = null,
        ICcIconIndex? ccIconIndex = null,
        ICcSpellIndex? ccSpellIndex = null)
    {
        _chatCaptureService = chatCaptureService;
        _chatEventParser = chatEventParser;
        _castSpellCatalog = castSpellCatalog;
        _heraldClientFactory = heraldClientFactory;
        _ccImmunityTracker = ccImmunityTracker;
        _overlayRenderer = overlayRenderer;
        _ocrWatchRegions = ocrWatchRegions ?? [];
        _diagnostics = diagnostics;
        _activeCharacterClass = activeCharacterClass;
        _activeCharacterLevel = activeCharacterLevel;
        _activeCharacterName = activeCharacterName?.Trim() ?? string.Empty;
        _activeCharacterStats = loadCharacterStats?.Invoke();
        _saveCharacterStats = saveCharacterStats;
        _dynamicCastSpeed = dynamicCastSpeed;
        _estimatedSpellDamage = estimatedSpellDamage;
        _ocrReplaySink = ocrReplaySink;
        _targetProfileCache = targetProfileCache;
        _onlineSync = onlineSync;
        _adapterValueSource = adapterValueSource;
        _alertSound = alertSound;
        _ccIconIndex = ccIconIndex;
        _ccSpellIndex = ccSpellIndex;
        _realmAbilityCooldowns = realmAbilityCooldowns ?? new Dictionary<string, int>(0);

        foreach (var shard in Enum.GetValues<ShardType>())
        {
            var client = _heraldClientFactory.Resolve(shard);
            if (client is IHeraldProfileUpdateSource updates)
            {
                if (_profileUpdateSources.Contains(updates))
                {
                    continue;
                }

                _profileUpdateSources.Add(updates);
                updates.TargetProfileUpdated += OnTargetProfileUpdated;
            }
        }
    }

    public async Task TickAsync(
        ScreenRegion region,
        ShardType shardType,
        int resistPercent,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var tickStopwatch = Stopwatch.StartNew();
        var frame = await CaptureFrameAsync(region, shardType, cancellationToken);
        ObserveCharacterStats(frame.OcrText, shardType, nowUtc);
        MergeAdapterStats(shardType, nowUtc);
        var parseResult = ParseFrame(frame, shardType, nowUtc);
        TrackCastEvents(parseResult, nowUtc);
        ApplyCompletedTargetLookup(nowUtc);
        TrackTargetEvents(parseResult, shardType, nowUtc, cancellationToken);
        TrackAbilityHits(parseResult, shardType, resistPercent, nowUtc);
        TrackNegationEvents(parseResult, nowUtc);
        TrackCombatEvents(parseResult, shardType, nowUtc);
        await RenderFrameAsync(frame.OcrText, nowUtc, shardType, cancellationToken);
        tickStopwatch.Stop();
        _diagnostics?.Log($"[Timing] tick: {tickStopwatch.ElapsedMilliseconds} ms");
    }

    /// <summary>Logs chat lines the capture layer actually saw — once per
    /// distinct line so OCR regions re-emitting the whole window every tick
    /// don't drown the diagnostics view. The real question users ask is
    /// "did my Slam line even arrive" and nothing answered that before.</summary>
    private void LogNewChatLines(string text, string label)
    {
        if (_diagnostics is null)
        {
            return;
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.Length > 200)
            {
                continue;
            }

            if (_seenChatLines.Add(line))
            {
                _seenChatLinesQueue.Enqueue(line);
                _diagnostics.Log($"[chat] {label}: {line}");
            }
        }

        while (_seenChatLinesQueue.Count > 400)
        {
            _seenChatLines.Remove(_seenChatLinesQueue.Dequeue());
        }
    }

    /// <summary>When stats memory read is live, the stats_* adapters carry the
    /// real (buffed) character-sheet numbers — merge them into the stats
    /// snapshot so dynamic cast speed and damage estimation don't depend on
    /// the character-stats OCR window ever having been open. The configured
    /// casting-speed/spell-damage bonuses ride along untouched.</summary>
    private void MergeAdapterStats(ShardType shardType, DateTimeOffset nowUtc)
    {
        var values = _adapterValueSource?.LatestAdapterValues;
        if (values is null
            || !int.TryParse(
                values.GetValueOrDefault("stats_dexterity")?.Trim(),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var dex))
        {
            return; // stats window never rendered — adapters stay empty
        }

        int? Num(string key) =>
            values.TryGetValue(key, out var raw) &&
            int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var n)
                ? n
                : null;

        var current = _activeCharacterStats;
        var name = values.TryGetValue("stats_name", out var rawName) &&
                   !string.IsNullOrWhiteSpace(rawName)
            ? rawName.Trim()
            : current?.CharacterName ?? _activeCharacterName;
        var merged = (current ?? new CharacterStatsSnapshot(
                shardType, name, null, null, null, null, null, null, null, null, 0, 0, nowUtc)) with
        {
            Shard = shardType,
            CharacterName = name,
            Strength = Num("stats_strength") ?? current?.Strength,
            Constitution = Num("stats_constitution") ?? current?.Constitution,
            Dexterity = dex,
            Quickness = Num("stats_quickness") ?? current?.Quickness,
            Intelligence = Num("stats_intelligence") ?? current?.Intelligence,
            Piety = Num("stats_piety") ?? current?.Piety,
            Empathy = Num("stats_empathy") ?? current?.Empathy,
            Charisma = Num("stats_charisma") ?? current?.Charisma
        };

        // Records compare by value — same stats, same timestamp → no save.
        if (merged == current)
        {
            return;
        }

        _activeCharacterStats = merged with { UpdatedUtc = nowUtc };
        try
        {
            _saveCharacterStats?.Invoke(_activeCharacterStats);
        }
        catch (Exception ex)
        {
            // A locked/unreachable stats DB must not fault the tick — the
            // overlay snapshot is already updated in memory.
            _diagnostics?.Log($"[Stats] save failed: {ex.Message}");
        }

        _diagnostics?.Log(
            $"[Stats] adapters | dex={dex} str={merged.Strength?.ToString() ?? "-"} " +
            $"con={merged.Constitution?.ToString() ?? "-"} qui={merged.Quickness?.ToString() ?? "-"}");
    }

    private readonly HashSet<string> _seenChatLines = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenChatLinesQueue = new();

    private sealed record FrameCapture(string OcrText, List<OcrReplayCapture> ReplayCaptures);

    private async Task<FrameCapture> CaptureFrameAsync(
        ScreenRegion region,
        ShardType shardType,
        CancellationToken cancellationToken)
    {
        var configuredCaptureRegions = _ocrWatchRegions.Count > 0;
        var captureRegions = _ocrWatchRegions.ToList();
        if (captureRegions.Count == 0 ||
            captureRegions.All(x => string.Equals(x.Key, "character-stats", StringComparison.OrdinalIgnoreCase)))
        {
            captureRegions.Insert(0, new OcrWatchRegion("chat", "Chat", region));
        }

        var ocrSegments = new List<string>();
        var replayCaptures = new List<OcrReplayCapture>();
        var batchDiagnostics = _chatCaptureService as IOcrCaptureBatchDiagnostics;
        batchDiagnostics?.BeginCaptureBatch();
        try
        {
            foreach (var captureRegion in captureRegions)
            {
                var regionStopwatch = Stopwatch.StartNew();
                try
                {
                    _diagnostics?.Log($"[OCR] capturing {captureRegion.Label} ({captureRegion.Region.X},{captureRegion.Region.Y},{captureRegion.Region.Width},{captureRegion.Region.Height})");
                    var text = _chatCaptureService is IWindowAwareChatCaptureService windowAwareCapture
                        ? await windowAwareCapture.CaptureWindowTextAsync(captureRegion, shardType, cancellationToken)
                        : await _chatCaptureService.CaptureChatTextAsync(captureRegion.Region, cancellationToken);
                    _diagnostics?.Log($"[OCR] {captureRegion.Label}: {text.Length} chars");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        LogNewChatLines(text, captureRegion.Label);
                        ocrSegments.Add(configuredCaptureRegions
                            ? $"[{captureRegion.Label}]\n{text}"
                            : text);
                    }
                    if (_ocrReplaySink is not null &&
                        _chatCaptureService is IOcrCaptureSnapshotSource replaySource &&
                        replaySource.LastCapturePng is { Length: > 0 } png)
                    {
                        replayCaptures.Add(new OcrReplayCapture(
                            captureRegion.Label,
                            captureRegion.Region,
                            png.ToArray(),
                            text,
                            replaySource.LastCaptureEngineName));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _diagnostics?.Log($"[OCR] {captureRegion.Label} failed: {ex.Message}");
                }
                finally
                {
                    _diagnostics?.Log($"[Timing] capture {captureRegion.Label}: {regionStopwatch.ElapsedMilliseconds} ms");
                }
            }
        }
        finally
        {
            batchDiagnostics?.CompleteCaptureBatch();
        }

        return new FrameCapture(
            string.Join(Environment.NewLine + Environment.NewLine, ocrSegments),
            replayCaptures);
    }

    private ChatParseResult ParseFrame(FrameCapture frame, ShardType shardType, DateTimeOffset nowUtc)
    {
        var parseStopwatch = Stopwatch.StartNew();
        string? fallbackTarget;
        lock (_targetLock)
        {
            fallbackTarget = _currentTargetName;
        }
        // The live adapter registry knows the real target even when no
        // "you target" line has been seen (loop started mid-fight).
        fallbackTarget ??= ReadAdapterTargetName();
        var parseResult = _chatEventParser.Parse(frame.OcrText, fallbackTarget);
        parseStopwatch.Stop();
        _diagnostics?.Log($"[Timing] parse: {parseStopwatch.ElapsedMilliseconds} ms");

        var replayStopwatch = Stopwatch.StartNew();
        _ocrReplaySink?.Record(shardType, _activeCharacterName, nowUtc, frame.ReplayCaptures, parseResult);
        replayStopwatch.Stop();
        _diagnostics?.Log($"[Timing] replay write: {replayStopwatch.ElapsedMilliseconds} ms");
        return parseResult;
    }

    private string? ReadAdapterTargetName()
    {
        var values = _adapterValueSource?.LatestAdapterValues;
        if (values is null ||
            !values.TryGetValue("summary_target", out var raw) ||
            string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        // summary_target renders as a small block — the name is the first line.
        var name = raw.Split('\n', '\r')[0].Trim().Trim('"', '\'', '.', ',');
        name = StripTargetDecorations(name);
        return name.Length is >= 2 and <= 40 && !name.Contains('=') ? name : null;
    }

    /// <summary>The adapter decorates target names the chat parser already
    /// folds — trailing "+"/"-" markers and a leading "the ". Feeding those to
    /// the shard herald produces 400s on names that resolve fine clean.</summary>
    private static string StripTargetDecorations(string name)
    {
        var trimmed = name.Trim();
        while (trimmed.Length > 0 && !char.IsLetterOrDigit(trimmed[0]))
        {
            trimmed = trimmed[1..];
        }
        while (trimmed.Length > 0 && !char.IsLetterOrDigit(trimmed[^1]))
        {
            trimmed = trimmed[..^1];
        }
        trimmed = trimmed.Trim();
        return trimmed.StartsWith("the ", StringComparison.OrdinalIgnoreCase)
            ? trimmed[4..].TrimStart()
            : trimmed;
    }

    private void TrackCastEvents(ChatParseResult parseResult, DateTimeOffset nowUtc)
    {
        var visibleCastEvents = parseResult.VisibleCastEvents
            ?? (parseResult.CastEvent is null ? [] : [parseResult.CastEvent]);
        var newCastEvents = _castEventTracker.ObserveFrame(
            visibleCastEvents,
            BuildCastEventKey,
            static x => x.OccurrenceOrdinal);
        foreach (var castEvent in newCastEvents)
        {
            if (castEvent.EventType == CastEventType.Completed)
            {
                OnCastCompleted(castEvent, nowUtc);
            }
            // Feed every event in order — an Interrupted that isn't the last
            // still has to clear the cast bar and fire its alert/sound.
            UpdateActiveCast(castEvent, nowUtc);
        }
    }

    /// <summary>A finished cast starts its recast cooldown (when the catalog
    /// knows one) and promotes realm abilities — some shards print RA use as
    /// a normal cast line.</summary>
    private void OnCastCompleted(CastEvent castEvent, DateTimeOffset nowUtc)
    {
        var spellName = NormalizeCastSpellName(castEvent.SpellName);
        if (string.IsNullOrWhiteSpace(spellName))
        {
            return;
        }

        // The live RA line is 'You cast a Purge II Spell!' - m_name carries the
        // trained level; the cooldown table keys the base name.
        var raName = StripRomanSuffix(spellName);
        if (_realmAbilityCooldowns.TryGetValue(raName, out var raCooldown)
            && !_realmAbilityUses.Any(x =>
                string.Equals(x.AbilityName, spellName, StringComparison.OrdinalIgnoreCase)
                && nowUtc - x.UsedUtc < TimeSpan.FromSeconds(10)))
        {
            _realmAbilityUses.Add(new RealmAbilityActivation(spellName, nowUtc, raCooldown));
            _diagnostics?.Log($"[RA] {spellName} (via cast line)");
        }

        // A completed cast of a known CC spell sets up the pending link: the
        // broadcast apply line that lands next converts to a real-duration
        // timer in RegisterBroadcastHit.
        if (_ccSpellIndex?.Resolve(spellName) is { } cc)
        {
            _pendingCcCast = new PendingCcCast(spellName, cc.Effect, cc.DurationSeconds, nowUtc.AddSeconds(3));
        }

        var spellInfo = _castSpellCatalog.FindBySpellName(spellName, _activeCharacterClass, _activeCharacterLevel);
        if (spellInfo?.RecastSeconds is > 0)
        {
            _spellCooldowns[spellInfo.SpellName] = new CooldownEntry(
                spellInfo.SpellName,
                nowUtc,
                nowUtc.AddSeconds(spellInfo.RecastSeconds.Value),
                spellInfo.Icon);
            _diagnostics?.Log($"[Cooldown] {spellInfo.SpellName} ready in {spellInfo.RecastSeconds.Value:0}s");
        }
    }

    private void TrackTargetEvents(
        ChatParseResult parseResult,
        ShardType shardType,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var visibleTargetEvents = parseResult.VisibleTargetEvents
            ?? (parseResult.TargetEvent is null ? [] : [parseResult.TargetEvent]);
        var newTargetEvents = _targetEventTracker.ObserveFrame(
            visibleTargetEvents,
            static x => x.Name.Trim(),
            static x => x.OccurrenceOrdinal);
        if (newTargetEvents.Count > 0)
        {
            _lastParsedTargetAtUtc = nowUtc;
        }
        // Only the positionally-LAST visible mention may drive a switch. The
        // tracker forgets names after two frames without their line visible —
        // so when a stale "You target" line resurfaces above the genuine
        // current target (OCR flicker, scrollback misread), it counts as new
        // while the real target does not. Taking the last *new* event would
        // flip back to the stale target; in a linear scrollback the bottom-most
        // mention is always the newest click.
        var lastVisible = visibleTargetEvents.LastOrDefault();
        var targetEvent = lastVisible is not null && newTargetEvents.Contains(lastVisible)
            ? lastVisible
            : null;
        if (targetEvent is null
            && parseResult.TargetEvent is not null
            && IsCurrentTarget(parseResult.TargetEvent.Name))
        {
            // Repeated observations of the current target still drive delayed herald retries.
            targetEvent = parseResult.TargetEvent;
        }

        // The adapter registry reports the live selection — a loop started
        // mid-fight (or chat that never showed the "you target" line) still
        // resolves the target. HandleTargetEvent dedupes repeats. But the
        // summary_target poll lags chat by a cycle — a stale emit right after
        // a real "You target" switch would flip the name back and
        // misattribute the next ability mention (live trace: stunned the
        // dummy, timer landed on the prior player target). Suppress
        // disagreeing adapter values briefly; if it still disagrees after the
        // window the chat line was missed and the adapter wins.
        if (targetEvent is null && ReadAdapterTargetName() is { } adapterTarget)
        {
            var adapterLagsChat = nowUtc - _lastParsedTargetAtUtc < AdapterTargetLagWindow;
            if (!adapterLagsChat || IsCurrentTarget(adapterTarget))
            {
                targetEvent = new TargetEvent(adapterTarget, TargetMembership.Unknown);
            }
        }

        if (targetEvent is not null)
        {
            HandleTargetEvent(targetEvent, shardType, nowUtc, cancellationToken);
            ApplyCompletedTargetLookup(nowUtc);
        }
    }

    private void TrackAbilityHits(ChatParseResult parseResult, ShardType shardType, int resistPercent, DateTimeOffset nowUtc)
    {
        var newAbilityHits = _abilityEventTracker.ObserveFrame(
            parseResult.AbilityHits,
            BuildAbilityEventKey,
            static x => x.OccurrenceOrdinal);
        foreach (var hit in newAbilityHits)
        {
            _ccImmunityTracker.RegisterSuccessfulHit(hit, GetTargetClass(hit.TargetName), resistPercent, nowUtc, shardType);
            if (hit.IsMeleeStyle)
            {
                _lastMeleeStyleHitAtUtc[NormalizeTimerTargetName(hit.TargetName)] = nowUtc;
            }
            if (hit.LandedSuccessfully)
            {
                _diagnostics?.Log(
                    $"[CC] {hit.AbilityName} → {hit.TargetName} ({hit.EffectType}, {hit.BaseDurationSeconds}s)");
            }
        }
    }

    /// <summary>Resists, immunity, and failed swings arrive in the same frame
    /// as the "You cast/perform" line — or scroll in a tick later. Retract
    /// only freshly created timers so an old immunity window survives a
    /// brand-new resisted attempt.</summary>
    private void TrackNegationEvents(ChatParseResult parseResult, DateTimeOffset nowUtc)
    {
        var newNegations = _negationEventTracker.ObserveFrame(
            parseResult.NegationEvents ?? [],
            static x => $"{x.Kind}|{x.TargetName ?? string.Empty}",
            static x => x.OccurrenceOrdinal);
        foreach (var negation in newNegations)
        {
            var names = new List<string>();
            if (!string.IsNullOrWhiteSpace(negation.TargetName))
            {
                names.Add(negation.TargetName);
            }
            else
            {
                // Unnamed negation ("you miss", "spell is cancelled") — prefer
                // the hit this frame resolved on: the resist belongs to that
                // cast's target, which may differ from the already-switched
                // current target.
                var frameTarget = parseResult.AbilityHits?.LastOrDefault()?.TargetName;
                if (!string.IsNullOrWhiteSpace(frameTarget))
                {
                    names.Add(frameTarget);
                }
                else
                {
                    lock (_targetLock)
                    {
                        if (!string.IsNullOrWhiteSpace(_currentTargetName))
                        {
                            names.Add(_currentTargetName);
                        }
                    }
                }
            }
            if (names.Count == 0)
            {
                continue;
            }

            // A resisted/immune spell can lag the cast line by a frame; a
            // failed swing must only undo the timer its own perform created.
            // A rejected application ("already has this effect") means the
            // prior timer is still valid — only a timer created by this
            // exact attempt (a frame earlier) may be retracted.
            if (negation.Kind == NegationKind.SwingFailed &&
                !names.Any(n => _lastMeleeStyleHitAtUtc.TryGetValue(NormalizeTimerTargetName(n), out var styleAt)
                                && nowUtc - styleAt < SwingPairWindow))
            {
                // Bare "You miss"/deflection lines fire on every auto-swing —
                // with no style hit resolving in the same combat event there
                // is nothing to retract.
                continue;
            }
            var maxAge = negation.Kind switch
            {
                NegationKind.SwingFailed or NegationKind.StyleFailed => TimeSpan.FromSeconds(3),
                // A cancelled song/cast retracts only a timer created in the
                // same breath — the effect genuinely runs while it plays, so
                // stopping later must not undo a real immunity.
                NegationKind.Cancelled => TimeSpan.FromSeconds(3),
                NegationKind.FailedApplication => TimeSpan.FromSeconds(1.5),
                _ => TimeSpan.FromSeconds(8)
            };
            _ccImmunityTracker.RetractFreshEntries(names, nowUtc, maxAge);
            _diagnostics?.Log(
                $"[CC] {negation.Kind} → retracted fresh timers for {string.Join(", ", names)}");
        }
    }

    /// <summary>Self-CC, incoming attacks, kills/deaths, and realm-ability
    /// activations — deduped like the other chat events so a line that stays
    /// on screen doesn't re-fire every tick.</summary>
    private void TrackCombatEvents(ChatParseResult parseResult, ShardType shardType, DateTimeOffset nowUtc)
    {
        var freshSelfCc = _selfCcTracker.ObserveFrame(
            parseResult.SelfCcEvents ?? [],
            static x => x.Effect.ToString(),
            static x => x.OccurrenceOrdinal);
        // Multiple CC lines in one frame — strongest wins; last-line-wins
        // would let a snare erase the stun banner.
        var selfCc = freshSelfCc.OrderByDescending(cc => CcSeverity(cc.Effect)).FirstOrDefault();
        if (selfCc is not null)
        {
            _selfCc = new SelfCcState(selfCc.Effect, nowUtc);
            _selfCcFromIcon = false;
            _diagnostics?.Log($"[SelfCC] {selfCc.Effect}");
            _alertSound?.Play(AlertKind.SelfCc);
        }

        // Effect-expire (Message3) lines end the self-CC banner at the real
        // expiry instead of the 90s fallback — purge, mez-break and natural
        // expiry all funnel through the same message. Root/snare share the
        // tracker bucket, so a snare-expire clears either.
        foreach (var expired in _selfCcExpireTracker.ObserveFrame(
                     parseResult.SelfCcExpiredEvents ?? [],
                     static x => x.Effect.ToString(),
                     static x => x.OccurrenceOrdinal))
        {
            if (_selfCc is { } active &&
                (active.Effect == expired.Effect ||
                 expired.Effect is ControlEffectType.Root or ControlEffectType.Snare &&
                 active.Effect is ControlEffectType.Root or ControlEffectType.Snare))
            {
                _selfCc = null;
                _selfCcFromIcon = false;
                _diagnostics?.Log($"[SelfCC] {expired.Effect} expired");
            }
        }

        // Broadcast effect lines (Message2/4) name a nearby player — applied
        // keeps the badge for 12s max (the line carries no duration; longest
        // real CC is ~9s), expired removes it immediately.
        foreach (var bc in _broadcastCcTracker.ObserveFrame(
                     parseResult.BroadcastCcEvents ?? [],
                     static x => $"{x.Name}|{x.Effect}|{x.Applied}",
                     static x => x.OccurrenceOrdinal))
        {
            if (bc.Applied)
            {
                _broadcastCc[bc.Name] = (bc.Effect, nowUtc.AddSeconds(12));
                RegisterBroadcastHit(bc, shardType, nowUtc);
            }
            else
            {
                _broadcastCc.Remove(bc.Name);
            }
            _diagnostics?.Log($"[Broadcast] {bc.Name} {(bc.Applied ? bc.Effect.ToString() : "expired")}");
        }

        foreach (var attack in _incomingAttackTracker.ObserveFrame(
                     parseResult.IncomingAttacks ?? [],
                     static x => x.Attacker,
                     static x => x.OccurrenceOrdinal))
        {
            _attackers.TryGetValue(attack.Attacker, out var entry);
            _attackers[attack.Attacker] = new PeelEntry(
                attack.Attacker, (entry?.HitCount ?? 0) + 1, nowUtc);
            if (entry is null)
            {
                // First sighting of this attacker — that's the alert moment,
                // not every swing afterwards.
                _alertSound?.Play(AlertKind.IncomingAttack);
            }
            _diagnostics?.Log($"[Combat] {attack.Attacker} hit you" +
                              (attack.Damage is { } dmg ? $" for {dmg}" : "") +
                              (attack.IsCritical ? " (crit)" : "") +
                              (attack.Missed ? " (missed)" : ""));
        }

        foreach (var life in _lifeEventTracker.ObserveFrame(
                     parseResult.LifeEvents ?? [],
                     static x => $"{x.Kind}|{x.OtherName}",
                     static x => x.OccurrenceOrdinal))
        {
            if (life.Kind == CombatLifeKind.Kill)
            {
                _diagnostics?.Log($"[Combat] you killed {life.OtherName}");
            }
            else
            {
                _diagnostics?.Log($"[Combat] you died" + (life.OtherName is { } killer ? $" to {killer}" : ""));
            }
        }

        foreach (var ra in _realmAbilityTracker.ObserveFrame(
                     parseResult.RealmAbilityEvents ?? [],
                     static x => x.AbilityName,
                     static x => x.OccurrenceOrdinal))
        {
            // The use-line regex accepts any capitalized phrase — only table-
            // known names earn a cooldown; trained-level suffixes resolve to
            // the base ability like the cast-line path does.
            var raName = StripRomanSuffix(ra.AbilityName.Trim());
            if (!_realmAbilityCooldowns.TryGetValue(raName, out var cooldown) &&
                !_realmAbilityCooldowns.TryGetValue(ra.AbilityName.Trim(), out cooldown))
            {
                continue;
            }
            _realmAbilityUses.Add(new RealmAbilityActivation(ra.AbilityName, nowUtc, cooldown));
            _diagnostics?.Log($"[RA] {ra.AbilityName}");
        }
    }

    private async Task RenderFrameAsync(string ocrText, DateTimeOffset nowUtc, ShardType shardType, CancellationToken cancellationToken)
    {
        var timers = _ccImmunityTracker.GetActiveTimers(nowUtc);
        UpdateReadyAlert(timers, nowUtc);
        if (_activeCast is not null && !_activeCast.IsActive(nowUtc))
        {
            _activeCast = null;
        }

        // Self-CC: no duration in chat — keep the banner for the longest
        // realistic CC (~90s), then drop it. Attackers fade after 10s.
        if (_selfCc is not null && nowUtc - _selfCc.StartedUtc > TimeSpan.FromSeconds(90))
        {
            _selfCc = null;
            _selfCcFromIcon = false;
            _selfCcNoIconStreak = 0;
        }
        foreach (var stale in _attackers
                     .Where(x => nowUtc - x.Value.LastSeenUtc > TimeSpan.FromSeconds(10))
                     .Select(x => x.Key).ToList())
        {
            _attackers.Remove(stale);
        }
        // Drop RA uses once their cooldown expired — unknown cooldowns keep a
        // 30-minute shelf life so the list can't grow forever.
        _realmAbilityUses.RemoveAll(x =>
            nowUtc - x.UsedUtc > TimeSpan.FromSeconds(x.CooldownSeconds ?? 1800));
        foreach (var ready in _spellCooldowns.Where(x => x.Value.ReadyUtc <= nowUtc)
                     .Select(x => x.Key).ToList())
        {
            _spellCooldowns.Remove(ready);
        }
        foreach (var stale in _broadcastCc.Where(x => x.Value.UntilUtc <= nowUtc)
                     .Select(x => x.Key).ToList())
        {
            _broadcastCc.Remove(stale);
        }

        var clientState = ClientStateExtractor.Extract(_adapterValueSource?.LatestAdapterValues, shardType);
        ApplySelfIconCc(clientState, nowUtc);

        var snapshot = new OverlaySnapshot(
            GetLastTarget(),
            timers,
            _activeCast,
            ocrText,
            _selfCc,
            _attackers.Values.OrderByDescending(x => x.LastSeenUtc).Take(6).ToList(),
            BuildCooldownLines(),
            ApplyBroadcastCc(clientState, nowUtc),
            _castInterruptedUntil > nowUtc ? _castInterruptedUntil : null);

        var renderStopwatch = Stopwatch.StartNew();
        await _overlayRenderer.RenderAsync(snapshot, cancellationToken);
        renderStopwatch.Stop();
        _diagnostics?.Log($"[Timing] render: {renderStopwatch.ElapsedMilliseconds} ms");
    }

    private static readonly ControlEffectType[] ReadinessCategories =
        [ControlEffectType.Stun, ControlEffectType.Mezz, ControlEffectType.Root, ControlEffectType.Nearsight];
    private readonly HashSet<ControlEffectType> _readyCategories = [];
    private string? _readyTarget;

    /// <summary>Ping when a CC category's immunity expires on the current
    /// target — only fires on immune→ready transitions for the same target,
    /// so retargeting doesn't spam the alert.</summary>
    private void UpdateReadyAlert(IReadOnlyCollection<CcTimerEntry> timers, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(_currentTargetName))
        {
            _readyCategories.Clear();
            _readyTarget = null;
            return;
        }

        var normalized = NormalizeTimerTargetName(_currentTargetName);
        var ready = ReadinessCategories
            .Where(c => !timers.Any(t => t.EffectType == c && t.RemainingSeconds(nowUtc) > 0 &&
                string.Equals(NormalizeTimerTargetName(t.TargetName), normalized,
                    StringComparison.OrdinalIgnoreCase)))
            .ToHashSet();

        if (string.Equals(normalized, _readyTarget, StringComparison.OrdinalIgnoreCase))
        {
            var newlyReady = ready.Except(_readyCategories).ToList();
            if (newlyReady.Count > 0)
            {
                _alertSound?.Play(AlertKind.CcReady);
                _diagnostics?.Log($"[Ready] {string.Join('+', newlyReady)} on {normalized}");
            }
        }

        _readyCategories.Clear();
        _readyCategories.UnionWith(ready);
        _readyTarget = normalized;
    }

    /// <summary>Same normalization as CcImmunityTracker/DesktopOverlayRenderer —
    /// adapter and chat names disagree on "the " prefixes and "---" suffixes.</summary>
    private static string NormalizeTimerTargetName(string name)
    {
        var trimmed = name.Trim().TrimEnd('-').TrimEnd();
        return trimmed.StartsWith("the ", StringComparison.OrdinalIgnoreCase)
            ? trimmed[4..].TrimStart()
            : trimmed;
    }

    /// <summary>A broadcast apply naming the current target = another
    /// player's CC landed when we never saw the cast line. Synthesize the
    /// tracker hit so timers + READY reflect it. When our own casted CC spell
    /// is still pending, its real server duration wins for any effect; without
    /// a cast, only stun gets the flat guess (3-11s band is tight — mez/root/
    /// snare durations vary too much to guess honestly). Deduped per effect.
    /// </summary>
    private void RegisterBroadcastHit(BroadcastCcEvent bc, ShardType shardType, DateTimeOffset nowUtc)
    {
        if (_currentTargetName is not { } target)
        {
            return;
        }

        var normalized = NormalizeTimerTargetName(target);
        if (!string.Equals(normalized, NormalizeTimerTargetName(bc.Name), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A pending casted CC spell supplies the real server duration for any
        // effect; without one only stun gets a guessed timer (its 3-11s band
        // is tight — mez/root/snare durations vary too much to guess honestly).
        var pending = _pendingCcCast;
        var pendingMatches = pending is not null &&
                             pending.ExpiresUtc >= nowUtc &&
                             pending.Effect == bc.Effect;
        if (!pendingMatches && bc.Effect != ControlEffectType.Stun)
        {
            return;
        }

        var alreadyTracked = _ccImmunityTracker.GetActiveTimers(nowUtc)
            .Any(x => x.EffectType == bc.Effect &&
                      string.Equals(NormalizeTimerTargetName(x.TargetName), normalized,
                          StringComparison.OrdinalIgnoreCase));
        if (alreadyTracked)
        {
            return;
        }

        var durationSeconds = pendingMatches ? pending!.DurationSeconds : BroadcastStunDurationSeconds;
        _ccImmunityTracker.RegisterSuccessfulHit(
            new AbilityHit(target, pendingMatches ? pending!.SpellName : "broadcast", "s", bc.Effect,
                durationSeconds, true, bc.OccurrenceOrdinal, null, false),
            GetTargetClass(target), 0, nowUtc, shardType);
        _diagnostics?.Log(
            $"[Broadcast] {bc.Effect} applied to target — synthesized timer ({durationSeconds}s, {(pendingMatches ? pending!.SpellName : "guess")})");
    }

    private const int BroadcastStunDurationSeconds = 11;

    private sealed record PendingCcCast(string SpellName, ControlEffectType Effect, int DurationSeconds, DateTimeOffset ExpiresUtc);

    /// <summary>Broadcast-CC (Message2) badges joined onto group members:
    /// name match attaches the active broadcast effect to that member's
    /// adapter row so the group frame can show it.</summary>
    private ClientStateSnapshot? ApplyBroadcastCc(ClientStateSnapshot? state, DateTimeOffset nowUtc)
    {
        if (state?.GroupMembers is not { Count: > 0 } members)
        {
            return state;
        }

        var changed = false;
        var joined = new List<GroupMemberState>(members.Count);
        foreach (var m in members)
        {
            // Adapter icons outlive the 12s broadcast window — a CC icon on the
            // member's strip badges them for as long as the effect is visible.
            var iconCc = IconCcFor(m);
            if (_broadcastCc.TryGetValue(m.Name, out var entry) && entry.UntilUtc > nowUtc)
            {
                var effect = CcSeverity(entry.Effect) >= CcSeverity(iconCc ?? ControlEffectType.Nearsight)
                    ? entry.Effect
                    : iconCc;
                joined.Add(m with { ActiveCc = effect });
                changed = true;
            }
            else if (iconCc is not null)
            {
                joined.Add(m with { ActiveCc = iconCc });
                changed = true;
            }
            else
            {
                joined.Add(m);
            }
        }

        return changed ? state with { GroupMembers = joined } : state;
    }

    private ControlEffectType? IconCcFor(GroupMemberState member)
    {
        if (_ccIconIndex is null || member.BuffIcons.Count == 0)
        {
            return null;
        }

        ControlEffectType? strongest = null;
        foreach (var icon in member.BuffIcons)
        {
            if (int.TryParse(icon, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var iconId) &&
                _ccIconIndex.Resolve(iconId) is { } effect &&
                (strongest is null || CcSeverity(effect) > CcSeverity(strongest.Value)))
            {
                strongest = effect;
            }
        }
        return strongest;
    }

    private static int CcSeverity(ControlEffectType effect)
    {
        return effect switch
        {
            ControlEffectType.Stun => 5,
            ControlEffectType.Mezz => 4,
            ControlEffectType.Root => 3,
            ControlEffectType.Snare => 2,
            ControlEffectType.Nearsight => 1,
            _ => 0,
        };
    }

    /// <summary>Icon backstop for self-CC: a CC icon on the self-effects strip
    /// sets the banner when chat never showed the apply line (scrollback merge,
    /// no chatlog). Icon-extraction jitters, so only icon-derived state is ever
    /// cleared by the icon disappearing — chat-confirmed state survives.</summary>
    private void ApplySelfIconCc(ClientStateSnapshot? state, DateTimeOffset nowUtc)
    {
        if (_ccIconIndex is null)
        {
            return;
        }

        ControlEffectType? strongest = null;
        foreach (var effect in state?.SelfEffects ?? [])
        {
            if (_ccIconIndex.Resolve(effect.IconId) is { } resolved &&
                (strongest is null || CcSeverity(resolved) > CcSeverity(strongest.Value)))
            {
                strongest = resolved;
            }
        }

        if (_selfCcFromIcon)
        {
            if (strongest is null)
            {
                _selfCc = null;
                _selfCcFromIcon = false;
                _diagnostics?.Log("[SelfCC] icon gone — banner cleared");
            }
            else if (_selfCc?.Effect != strongest)
            {
                _selfCc = new SelfCcState(strongest.Value, nowUtc);
                _diagnostics?.Log($"[SelfCC] {strongest} (icon)");
            }
        }
        else if (_selfCc is null && strongest is not null)
        {
            _selfCc = new SelfCcState(strongest.Value, nowUtc);
            _selfCcFromIcon = true;
            _diagnostics?.Log($"[SelfCC] {strongest} (icon)");
        }
        else if (_selfCc is not null &&
                 state?.SelfEffectsPolled == true &&
                 strongest is null &&
                 nowUtc - _selfCc.StartedUtc > TimeSpan.FromSeconds(1.5))
        {
            // Chat-derived banner + live strip shows no CC icon two polls in
            // a row — the expire line never arrived; don't wait out the 90s
            // cap. The age gate covers cast→icon application lag.
            if (++_selfCcNoIconStreak >= 2)
            {
                _diagnostics?.Log("[SelfCC] no CC icon on polled strip — banner cleared");
                _selfCc = null;
                _selfCcNoIconStreak = 0;
            }
        }
        else
        {
            _selfCcNoIconStreak = 0;
        }
    }

    private int _selfCcNoIconStreak;

    /// <summary>RA activations + spell recasts as one countdown list —
    /// ready-time when the cooldown is known, else used-time only.</summary>
    private List<CooldownEntry> BuildCooldownLines()
    {
        return _realmAbilityUses
            .Select(x => new CooldownEntry(
                x.AbilityName,
                x.UsedUtc,
                x.CooldownSeconds is { } cd ? x.UsedUtc.AddSeconds(cd) : null))
            .Concat(_spellCooldowns.Values)
            .OrderByDescending(x => x.UsedUtc)
            .Take(12)
            .ToList();
    }

    private void UpdateActiveCast(CastEvent? castEvent, DateTimeOffset nowUtc)
    {
        if (castEvent is null)
        {
            return;
        }

        if (castEvent.EventType == CastEventType.Completed)
        {
            var completedSpellName = NormalizeCastSpellName(castEvent.SpellName);
            if (_activeCast is null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(completedSpellName) ||
                string.Equals(_activeCast.SpellName, completedSpellName, StringComparison.OrdinalIgnoreCase))
            {
                _activeCast = null;
            }

            return;
        }

        if (castEvent.EventType == CastEventType.Interrupted)
        {
            _activeCast = null;
            _castInterruptedUntil = nowUtc.AddSeconds(1.4);
            _diagnostics?.Log("[Cast] interrupted");
            _alertSound?.Play(AlertKind.CastInterrupted);
            return;
        }

        var spellName = NormalizeCastSpellName(castEvent.SpellName);
        if (string.IsNullOrWhiteSpace(spellName))
        {
            return;
        }

        if (_activeCast is not null &&
            _activeCast.IsActive(nowUtc) &&
            string.Equals(_activeCast.SpellName, spellName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var spellInfo = _castSpellCatalog.FindBySpellName(spellName, _activeCharacterClass, _activeCharacterLevel);
        if (spellInfo is null || spellInfo.CastTimeSeconds <= 0)
        {
            _diagnostics?.Log($"[Cast] no cast metadata for {spellName}");
            return;
        }

        var adjustedCastTime = CastMetricsCalculator.CalculateCastTime(
            spellInfo.CastTimeSeconds,
            _activeCharacterStats,
            _dynamicCastSpeed,
            spellInfo.IsFixedCastTime);
        var estimatedDamage = CastMetricsCalculator.EstimateDamage(
            spellInfo,
            _activeCharacterStats,
            _activeCharacterClass,
            _estimatedSpellDamage);
        _activeCast = new CastBarState(
            spellInfo.SpellName,
            adjustedCastTime,
            nowUtc,
            nowUtc.AddSeconds(adjustedCastTime),
            spellInfo.Icon,
            estimatedDamage,
            spellInfo.DamageType,
            spellInfo.CastTimeSeconds);
    }

    private void ObserveCharacterStats(string ocrText, ShardType shard, DateTimeOffset nowUtc)
    {
        var parsed = CharacterStatsParser.Parse(
            ocrText,
            shard,
            _activeCharacterName,
            _activeCharacterStats,
            nowUtc);
        if (parsed is null)
        {
            _pendingStatsKey = null;
            _pendingStatsObservations = 0;
            return;
        }

        var key = CharacterStatsParser.StabilityKey(parsed);
        if (!string.Equals(key, _pendingStatsKey, StringComparison.Ordinal))
        {
            _pendingStatsKey = key;
            _pendingStatsObservations = 1;
            return;
        }
        _pendingStatsObservations++;
        if (_pendingStatsObservations < 2 ||
            string.Equals(CharacterStatsParser.StabilityKey(_activeCharacterStats ?? parsed), key, StringComparison.Ordinal) &&
            _activeCharacterStats is not null)
        {
            return;
        }

        _activeCharacterStats = parsed;
        try
        {
            _saveCharacterStats?.Invoke(parsed);
        }
        catch (Exception ex)
        {
            _diagnostics?.Log($"[Stats] save failed: {ex.Message}");
        }

        _diagnostics?.Log(
            $"[Stats] {_activeCharacterName} updated | dex={parsed.Dexterity?.ToString() ?? "-"} " +
            $"cast-speed={parsed.CastingSpeedPercent:0.##}% spell-damage={parsed.SpellDamagePercent:0.##}%");
    }

    private static string NormalizeCastSpellName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var normalized = raw.Trim();
        normalized = Regex.Replace(normalized, @"^(?:a|an|the)\s+", string.Empty, RegexOptions.IgnoreCase);
        normalized = Regex.Replace(normalized, @"\s+spell$", string.Empty, RegexOptions.IgnoreCase);
        normalized = Regex.Replace(normalized, @"\s+", " ");
        return normalized.Trim();
    }

    /// <summary>'Purge II' -> 'Purge' — Roman-level suffixes only ever appear
    /// on realm-ability names (m_name carries the trained level).</summary>
    private static string StripRomanSuffix(string name)
    {
        var match = Regex.Match(name, @"\s+(?:I{1,3}|IV|V|VI{0,3}|IX|X)$");
        return match.Success ? name[..match.Index].Trim() : name;
    }

    private static string BuildCastEventKey(CastEvent castEvent)
    {
        return $"{castEvent.EventType}|{NormalizeCastSpellName(castEvent.SpellName)}";
    }

    private static string BuildAbilityEventKey(AbilityHit hit)
    {
        // 'landed' deliberately excluded: a resist line scrolling in/out
        // between frames flips it, which would re-emit the hit (and could
        // resurrect a timer for a hit the game actually resisted).
        return $"{hit.TargetName}|{hit.AbilityName}|{hit.SkillCode}|{hit.EffectType}";
    }

    private bool IsCurrentTarget(string targetName)
    {
        lock (_targetLock)
        {
            return string.Equals(_currentTargetName, targetName.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private void HandleTargetEvent(
        TargetEvent targetEvent,
        ShardType shardType,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var targetName = targetEvent.Name.Trim();
        if (string.IsNullOrWhiteSpace(targetName))
        {
            return;
        }

        CancellationTokenSource? previousLookup = null;
        var logNonMember = false;
        var startedLookup = false;

        lock (_targetLock)
        {
            var targetChanged = !string.Equals(targetName, _currentTargetName, StringComparison.OrdinalIgnoreCase)
                || shardType != _currentTargetShard;
            // Herald already told us this name has no player profile (mob/NPC)
            // — treat it like a parser-confirmed non-member instead of
            // re-querying every few seconds while the mob stays targeted.
            var effectiveMembership = _knownNonPlayerTargets.Contains(NonPlayerKey(shardType, targetName))
                ? TargetMembership.NonMember
                : targetEvent.Membership;

            if (effectiveMembership == TargetMembership.NonMember)
            {
                if (targetChanged || _currentTargetMembership != TargetMembership.NonMember)
                {
                    previousLookup = ResetCurrentTargetLocked(targetName, shardType, TargetMembership.NonMember);
                    _nextTargetLookupAtUtc = DateTimeOffset.MaxValue;
                    logNonMember = true;
                }
            }
            else if (targetChanged || _currentTargetMembership == TargetMembership.NonMember)
            {
                previousLookup = ResetCurrentTargetLocked(targetName, shardType, effectiveMembership);
                RestoreCachedPlayerTargetLocked(targetEvent, shardType);
                SetPendingPlayerTargetLocked(targetEvent);
                startedLookup = StartTargetLookupLocked(targetName, shardType, nowUtc, cancellationToken);
            }
            else
            {
                if (targetEvent.Membership == TargetMembership.Member &&
                    _currentTargetMembership != TargetMembership.Member)
                {
                    _currentTargetMembership = TargetMembership.Member;
                    RestoreCachedPlayerTargetLocked(targetEvent, shardType);
                    SetPendingPlayerTargetLocked(targetEvent);
                }

                var displayedTarget = _lastTarget;
                var hasCurrentTargetProfile = displayedTarget is not null
                    && string.Equals(displayedTarget.Name, targetName, StringComparison.OrdinalIgnoreCase);
                var shouldRetryMissingProfile = !hasCurrentTargetProfile && nowUtc >= _nextTargetLookupAtUtc;
                var shouldRefreshIncompleteProfile = displayedTarget is not null
                    && hasCurrentTargetProfile
                    && IsIncomplete(displayedTarget)
                    && nowUtc - _lastLookupAtUtc >= IncompleteProfileRefreshDelay;
                if (_targetLookupTask is null && (shouldRetryMissingProfile || shouldRefreshIncompleteProfile))
                {
                    startedLookup = StartTargetLookupLocked(targetName, shardType, nowUtc, cancellationToken);
                }
            }
        }

        previousLookup?.Cancel();
        previousLookup?.Dispose();

        if (logNonMember)
        {
            _diagnostics?.Log($"[Target] ignored non-member target: {targetName}; keeping last resolved player.");
        }
        else if (startedLookup)
        {
            var membership = targetEvent.Membership.ToString().ToLowerInvariant();
            _diagnostics?.Log($"[Target] resolving {targetName} asynchronously | membership={membership}");
        }
    }

    private CancellationTokenSource? ResetCurrentTargetLocked(
        string targetName,
        ShardType shardType,
        TargetMembership membership)
    {
        var previousLookup = _targetLookupCts;
        _targetLookupCts = null;
        _targetLookupTask = null;
        _targetGeneration++;
        _currentTargetName = targetName;
        _currentTargetShard = shardType;
        _currentTargetMembership = membership;
        _lastLookupAtUtc = DateTimeOffset.MinValue;
        _nextTargetLookupAtUtc = DateTimeOffset.MinValue;
        return previousLookup;
    }

    private void SetPendingPlayerTargetLocked(TargetEvent targetEvent)
    {
        if (targetEvent.Membership != TargetMembership.Member ||
            string.Equals(_lastTarget?.Name, targetEvent.Name, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Show the confirmed player name immediately. The herald result fills
        // class, guild, rank, and solo kills without blocking the overlay.
        _lastTarget = new TargetProfile(targetEvent.Name, null, null, null, null, null) { IsLoading = true };
    }

    private void RestoreCachedPlayerTargetLocked(TargetEvent targetEvent, ShardType shardType)
    {
        if (targetEvent.Membership != TargetMembership.Member || _targetProfileCache is null)
        {
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var cached = _targetProfileCache.Load(shardType, targetEvent.Name);
            if (cached is not null)
            {
                if (!string.Equals(cached.Name, targetEvent.Name, StringComparison.OrdinalIgnoreCase))
                {
                    cached = cached with { Name = targetEvent.Name };
                }

                _lastTarget = cached;
                _diagnostics?.Log($"[Target] cache hit for {cached.Name}; refreshing in background.");
            }
        }
        catch (Exception ex)
        {
            _diagnostics?.Log($"[Target] cache read failed for {targetEvent.Name}: {ex.Message}");
        }
        finally
        {
            stopwatch.Stop();
            _diagnostics?.Log($"[Timing] cache read: {stopwatch.ElapsedMilliseconds} ms");
        }
    }

    private bool StartTargetLookupLocked(
        string targetName,
        ShardType shardType,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (_targetLookupTask is not null)
        {
            return false;
        }

        // A name that just failed backs off per-name — tab-targeting back to
        // it must not re-fire immediately. The retry path keeps evaluating
        // each tick and this returns true once the backoff lapses.
        var backoffKey = NonPlayerKey(shardType, targetName);
        if (_failedLookups.TryGetValue(backoffKey, out var notBeforeUtc)
            && nowUtc < notBeforeUtc)
        {
            return false;
        }

        // Throttle consecutive lookups — tab-targeting a group fires one per
        // target and the shard herald 429s under the burst. Both callers
        // re-evaluate every tick, so a deferred lookup fires on the first
        // tick past the interval; uses the tick's synthetic clock like the
        // rest of the retry logic.
        if (nowUtc - _lastLookupStartUtc < MinApiCallInterval)
        {
            return false;
        }

        var client = _heraldClientFactory.Resolve(shardType);
        _lastLookupStartedAtUtc = DateTimeOffset.UtcNow;
        _lastLookupStartUtc = nowUtc;
        _targetLookupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _targetLookupTask = LookupTargetAsync(
            client,
            _onlineSync,
            targetName,
            shardType,
            _targetGeneration,
            _targetLookupCts.Token);
        return true;
    }

    private static async Task<TargetLookupResult> LookupTargetAsync(
        IHeraldClient client,
        IOnlineSyncService? onlineSync,
        string targetName,
        ShardType shardType,
        long generation,
        CancellationToken cancellationToken)
    {
        if (onlineSync is not null)
        {
            try
            {
                var onlineResult = await onlineSync.TryDownloadAsync(shardType, targetName, cancellationToken).ConfigureAwait(false);
                if (onlineResult.Profile is not null)
                {
                    return new TargetLookupResult(targetName, shardType, generation, onlineResult.Profile, null, false);
                }
            }
            catch
            {
                // Swallow online lookup errors and fall through to herald.
            }
        }

        try
        {
            var profile = await client.GetTargetProfileAsync(targetName, cancellationToken).ConfigureAwait(false);
            return new TargetLookupResult(targetName, shardType, generation, profile, null, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new TargetLookupResult(targetName, shardType, generation, null, null, true);
        }
        catch (Exception ex)
        {
            return new TargetLookupResult(targetName, shardType, generation, null, ex, false);
        }
    }

    private void ApplyCompletedTargetLookup(DateTimeOffset nowUtc)
    {
        TargetLookupResult result;
        CancellationTokenSource? completedLookupCts;
        TargetProfile? profileToCache = null;
        lock (_targetLock)
        {
            if (_targetLookupTask is null || !_targetLookupTask.IsCompleted)
            {
                return;
            }

            result = _targetLookupTask.GetAwaiter().GetResult();
            completedLookupCts = _targetLookupCts;
            _targetLookupTask = null;
            _targetLookupCts = null;
        }

        completedLookupCts?.Dispose();

        var applied = false;
        lock (_targetLock)
        {
            if (result.Generation != _targetGeneration
                || result.ShardType != _currentTargetShard
                || !string.Equals(result.TargetName, _currentTargetName, StringComparison.OrdinalIgnoreCase)
                || _currentTargetMembership == TargetMembership.NonMember)
            {
                return;
            }

            if (result.Canceled)
            {
                return;
            }

            if (_lastLookupStartedAtUtc != DateTimeOffset.MinValue)
            {
                var lookupDuration = nowUtc - _lastLookupStartedAtUtc;
                _diagnostics?.Log($"[Timing] target lookup: {lookupDuration.TotalMilliseconds:F0} ms");
            }

            _lastLookupAtUtc = nowUtc;
            ClearLoadingPlaceholderLocked(result.TargetName);
            if (result.Profile is null)
            {
                if (result.Error is null)
                {
                    // Authoritative negative — the shard answered but the name
                    // has no player fields (mob/NPC). Remember it so neither
                    // the standing target nor a re-target re-queries herald.
                    _knownNonPlayerTargets.Add(NonPlayerKey(result.ShardType, result.TargetName));
                    _nextTargetLookupAtUtc = DateTimeOffset.MaxValue;
                }
                else
                {
                    var backoff = LookupBackoffFor(result.Error);
                    _failedLookups[NonPlayerKey(result.ShardType, result.TargetName)] = nowUtc.Add(backoff);
                    _nextTargetLookupAtUtc = nowUtc.Add(backoff);
                }
            }
            else if (HasPlayerData(result.Profile))
            {
                var profile = result.Profile!;
                if (!string.Equals(profile.Name, result.TargetName, StringComparison.OrdinalIgnoreCase))
                {
                    profile = profile with { Name = result.TargetName };
                }

                _failedLookups.Remove(NonPlayerKey(result.ShardType, result.TargetName));
                _lastTarget = profile;
                _currentTargetMembership = TargetMembership.Member;
                _nextTargetLookupAtUtc = DateTimeOffset.MaxValue;
                profileToCache = profile;
                applied = true;
            }
            else if (result.Error is null)
            {
                // Profile object with no player fields — same authoritative
                // negative, keep it off the retry loop too.
                _knownNonPlayerTargets.Add(NonPlayerKey(result.ShardType, result.TargetName));
                _nextTargetLookupAtUtc = DateTimeOffset.MaxValue;
            }
            else
            {
                _nextTargetLookupAtUtc = nowUtc.Add(FailedLookupRetryDelay);
            }
        }

        if (result.Error is not null)
        {
            _diagnostics?.Log($"[Target] lookup failed for {result.TargetName}: {result.Error.Message}; retrying later.");
        }
        else if (result.Profile is null)
        {
            _diagnostics?.Log($"[Target] herald returned no profile for {result.TargetName}; keeping last resolved player.");
        }
        else if (!applied)
        {
            _diagnostics?.Log($"[Target] {result.TargetName} is not a player (no player fields); keeping last resolved player.");
        }
        else if (applied)
        {
            var profile = result.Profile;
            var classSource = !string.IsNullOrWhiteSpace(profile.Class) ? "herald" : "none";
            _diagnostics?.Log($"[Target] {result.TargetName} resolved | class={profile.Class ?? "-"} source={classSource} guild={profile.Guild ?? "-"} level={profile.Level?.ToString() ?? "-"} rr={profile.RealmRank ?? "-"}");
        }

        if (profileToCache is not null)
        {
            TrySaveTargetProfile(result.ShardType, profileToCache);
            TryUploadProfileOnline(result.ShardType, profileToCache);
        }
    }

    /// <summary>A failed or negative lookup must not leave the overlay showing
    /// "Loading..." forever — drop the placeholder flag so the bare name shows.
    /// A later successful retry still overwrites this with the full profile.</summary>
    private void ClearLoadingPlaceholderLocked(string targetName)
    {
        if (_lastTarget is not null
            && _lastTarget.IsLoading
            && string.Equals(_lastTarget.Name, targetName, StringComparison.OrdinalIgnoreCase))
        {
            _lastTarget = _lastTarget with { IsLoading = false };
        }
    }

    /// <summary>A lookup result with no player fields is a clicked
    /// mob/NPC/object — never let it overwrite the last resolved player.</summary>
    private static bool HasPlayerData(TargetProfile? profile) =>
        profile is not null &&
        (!string.IsNullOrWhiteSpace(profile.Class)
         || !string.IsNullOrWhiteSpace(profile.Guild)
         || profile.Level is not null
         || !string.IsNullOrWhiteSpace(profile.RealmRank)
         || profile.SoloKills is not null);

    private static bool IsIncomplete(TargetProfile profile)
    {
        // Guild is deliberately absent — guildless players are common and a
        // missing guild is a valid final state, not a parse gap. Treating it
        // as incomplete re-queries herald every 30s forever, burning the
        // shard's tiny rate budget that real clicks need.
        return profile.Level is null
            || string.IsNullOrWhiteSpace(profile.RealmRank);
    }

    /// <summary>Backoff for a failed lookup by HTTP status — a 400 means the
    /// name itself can't resolve (decorations the sanitizer missed), a 429 is
    /// the herald rate-limiting, anything else is a transient blip.</summary>
    private static TimeSpan LookupBackoffFor(Exception? error)
    {
        if (error is System.Net.Http.HttpRequestException hre && hre.StatusCode is { } status)
        {
            if (status == System.Net.HttpStatusCode.BadRequest)
            {
                return BadRequestBackoff;
            }
            if (status == System.Net.HttpStatusCode.TooManyRequests)
            {
                return RateLimitBackoff;
            }
        }
        return FailedLookupRetryDelay;
    }

    private string? GetTargetClass(string targetName)
    {
        lock (_targetLock)
        {
            var displayedTarget = _lastTarget;
            return displayedTarget is not null
                && string.Equals(displayedTarget.Name, targetName, StringComparison.OrdinalIgnoreCase)
                ? displayedTarget.Class
                : null;
        }
    }

    private TargetProfile? GetLastTarget()
    {
        lock (_targetLock)
        {
            return _lastTarget;
        }
    }

    private void OnTargetProfileUpdated(TargetProfile profile)
    {
        ShardType shardType;
        var shouldCache = false;
        lock (_targetLock)
        {
            var updatesDisplayedPlayer = string.Equals(_lastTarget?.Name, profile.Name, StringComparison.OrdinalIgnoreCase);
            var updatesCurrentPlayer = _currentTargetMembership != TargetMembership.NonMember
                && string.Equals(_currentTargetName, profile.Name, StringComparison.OrdinalIgnoreCase);
            if (!updatesDisplayedPlayer && !updatesCurrentPlayer)
            {
                return;
            }

            _lastTarget = profile;
            shardType = _currentTargetShard;
            shouldCache = true;
            _diagnostics?.Log($"[Target] async update {profile.Name} | solo={profile.SoloKills?.ToString() ?? "-"}");
        }

        if (shouldCache)
        {
            TrySaveTargetProfile(shardType, profile);
        }
    }

    private void TrySaveTargetProfile(ShardType shardType, TargetProfile profile)
    {
        try
        {
            _targetProfileCache?.Save(shardType, profile);
        }
        catch (Exception ex)
        {
            _diagnostics?.Log($"[Target] cache write failed for {profile.Name}: {ex.Message}");
        }
    }

    private void TryUploadProfileOnline(ShardType shardType, TargetProfile profile)
    {
        if (_onlineSync is null || _onlineSync.Mode != OnlineSyncMode.ReadWrite)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _onlineSync.TryUploadAsync(shardType, profile).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort upload; diagnostics are handled by the sync service/client.
            }
        });
    }

    public void Dispose()
    {
        foreach (var updates in _profileUpdateSources)
        {
            updates.TargetProfileUpdated -= OnTargetProfileUpdated;
        }

        CancellationTokenSource? lookupCts;
        lock (_targetLock)
        {
            _targetGeneration++;
            lookupCts = _targetLookupCts;
            _targetLookupCts = null;
            _targetLookupTask = null;
        }

        lookupCts?.Cancel();
        lookupCts?.Dispose();
        (_ocrReplaySink as IDisposable)?.Dispose();
    }

    private sealed record TargetLookupResult(
        string TargetName,
        ShardType ShardType,
        long Generation,
        TargetProfile? Profile,
        Exception? Error,
        bool Canceled);

    private sealed class VisibleEventTracker
    {
        private readonly int _missingFramesBeforeReset;
        private readonly Dictionary<string, Observation> _observations = new(StringComparer.OrdinalIgnoreCase);
        private long _frame;

        public VisibleEventTracker(int missingFramesBeforeReset = 2)
        {
            _missingFramesBeforeReset = Math.Max(1, missingFramesBeforeReset);
        }

        public IReadOnlyList<T> ObserveFrame<T>(
            IEnumerable<T> visibleEvents,
            Func<T, string> getKey,
            Func<T, int> getOrdinal)
        {
            _frame++;
            var events = visibleEvents.ToList();
            var previousMaximums = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in events)
            {
                var key = getKey(item);
                if (!previousMaximums.ContainsKey(key))
                {
                    previousMaximums[key] = _observations.TryGetValue(key, out var observation)
                        ? observation.MaximumOrdinal
                        : 0;
                }
            }

            var newlyVisible = new List<T>();
            var emittedOccurrences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in events)
            {
                var key = getKey(item);
                var ordinal = Math.Max(1, getOrdinal(item));
                if (ordinal > previousMaximums[key]
                    && emittedOccurrences.Add($"{key}\u001f{ordinal}"))
                {
                    newlyVisible.Add(item);
                }
            }

            foreach (var group in events.GroupBy(getKey, StringComparer.OrdinalIgnoreCase))
            {
                _observations[group.Key] = new Observation(
                    group.Max(item => Math.Max(1, getOrdinal(item))),
                    _frame);
            }

            foreach (var staleKey in _observations
                         .Where(x => _frame - x.Value.LastSeenFrame >= _missingFramesBeforeReset)
                         .Select(x => x.Key)
                         .ToList())
            {
                _observations.Remove(staleKey);
            }

            return newlyVisible;
        }

        private sealed record Observation(int MaximumOrdinal, long LastSeenFrame);
    }
}
