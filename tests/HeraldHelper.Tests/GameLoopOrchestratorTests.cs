using HeraldHelper.Application.Contracts;
using HeraldHelper.Application.Models;
using HeraldHelper.Application.Services;
using HeraldHelper.Desktop;
using HeraldHelper.Domain.Enums;
using HeraldHelper.Domain.Models;
using HeraldHelper.Infrastructure.Parsing;

namespace HeraldHelper.Tests;

public sealed class GameLoopOrchestratorTests
{
    [Fact]
    public async Task TickAsync_ResolvesMemberTargetAndRendersResolvedProfile()
    {
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            new TargetEvent("TargetA", IsMemberTarget: true),
            []));
        var heraldClient = new FakeHeraldClient(
            new TargetProfile("TargetA", "Guild", "Hero", 50, "RR5L0", 12));
        var heraldFactory = new FakeHeraldClientFactory(heraldClient);
        var castCatalog = new FakeCastSpellCatalog();
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: DateTimeOffset.UtcNow,
            cancellationToken: CancellationToken.None);

        Assert.Equal(1, heraldClient.CallCount);
        Assert.NotNull(overlay.LastSnapshot);
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal("Hero", overlay.LastSnapshot.Target?.Class);
        Assert.Equal("ignored", overlay.LastSnapshot.RawOcrText);
    }

    [Fact]
    public async Task TickAsync_DoesNotResolveNonMemberTarget()
    {
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            new TargetEvent("NotAMember", IsMemberTarget: false),
            []));
        var heraldClient = new FakeHeraldClient(
            new TargetProfile("NotAMember", "Guild", "Hero", 50, "RR5L0", 12));
        var heraldFactory = new FakeHeraldClientFactory(heraldClient);
        var castCatalog = new FakeCastSpellCatalog();
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: DateTimeOffset.UtcNow,
            cancellationToken: CancellationToken.None);

        Assert.Equal(0, heraldClient.CallCount);
        Assert.NotNull(overlay.LastSnapshot);
        Assert.Null(overlay.LastSnapshot!.Target);
    }

    [Fact]
    public async Task TickAsync_AbilityLineWithoutTargetMention_ResolvesToCurrentTarget()
    {
        // Incremental sources (scrollback/chatlog) emit only new lines — the
        // "you target" line is long gone by the time the style fires. The hit
        // must resolve against the tracked current target.
        var now = DateTimeOffset.UtcNow;
        var capture = new SequenceChatCaptureService(
        [
            "You target [Alice].",
            "You perform your Slam perfectly!"
        ]);
        var parser = new AbilitiesChatEventParser(
        [
            new AbilityDefinition("Slam", "m", 9, ControlEffectType.Stun)
        ]);
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker,
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddMilliseconds(400), CancellationToken.None);

        var hit = Assert.Single(tracker.RegisteredHits);
        Assert.Equal("Alice", hit.TargetName);
        Assert.Equal("Slam", hit.AbilityName);
        Assert.Equal(ControlEffectType.Stun, hit.EffectType);
    }

    [Fact]
    public async Task TickAsync_CancelledSongRetractsPhantomTimer()
    {
        // Live trace (Minstrel): 'You begin playing Commanding Cadence!'
        // registers the mez hit immediately; the player cancels before the
        // first pulse lands — 'Your spell is cancelled!' must retract the
        // fresh entry instead of leaving a phantom timer on the target.
        var now = DateTimeOffset.UtcNow;
        var capture = new SequenceChatCaptureService(
        [
            "You target [Level 50 Training Dummy].",
            "You begin playing Commanding Cadence!",
            "Your spell is cancelled!"
        ]);
        var parser = new AbilitiesChatEventParser(
        [
            new AbilityDefinition("Commanding Cadence", "i", 29, ControlEffectType.Mezz)
        ]);
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker,
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddMilliseconds(300), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);

        var hit = Assert.Single(tracker.RegisteredHits);
        Assert.Equal("Commanding Cadence", hit.AbilityName);
        var retraction = Assert.Single(tracker.Retracted);
        Assert.Contains(retraction.Names, n => n.Contains("Training Dummy", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TickAsync_NonPlayerHeraldResultStopsRepeatLookups()
    {
        // Herald answers a mob/NPC name with an empty profile — that answer
        // never changes, so the old every-5s retry was pure API spam while a
        // training dummy stayed targeted.
        var now = DateTimeOffset.UtcNow;
        var targetEvent = new TargetEvent("Level 50 Training Dummy", TargetMembership.Unknown);
        var parser = new FakeChatEventParser(new ChatParseResult(
            targetEvent, [], VisibleTargetEvents: [targetEvent]));
        var herald = new FakeHeraldClient(null);
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(herald),
            new RecordingCcImmunityTracker(),
            new RecordingOverlayRenderer());

        for (var i = 0; i < 5; i++)
        {
            await orchestrator.TickAsync(
                new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10,
                now.AddSeconds(i * 6), CancellationToken.None);
        }

        Assert.Equal(1, herald.CallCount);
    }

    [Fact]
    public async Task TickAsync_NonPlayerCacheIsShardScoped()
    {
        // A mob name marked non-player on Eden must not suppress the same
        // name lookup on Blackthorn — shards share no player namespace.
        var now = DateTimeOffset.UtcNow;
        var targetEvent = new TargetEvent("Bob", TargetMembership.Unknown);
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(targetEvent, [], VisibleTargetEvents: [targetEvent]),
            new ChatParseResult(targetEvent, [], VisibleTargetEvents: [targetEvent])
        ]);
        var herald = new FakeHeraldClient(null);
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(herald),
            new RecordingCcImmunityTracker(),
            new RecordingOverlayRenderer());

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        // Same name, other shard — must still query herald.
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Blackthorn, 10, now.AddSeconds(1), CancellationToken.None);

        Assert.Equal(2, herald.CallCount);
    }

    [Fact]
    public async Task TickAsync_AlertsOnceWhenCcImmunityExpires()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            new TargetEvent("Alice", IsMemberTarget: true),
            []));
        var tracker = new CcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var alerts = new RecordingAlertSound();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker, overlay, alertSound: alerts);

        // Establish the target — all categories open, baseline recorded.
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);

        // Stun lands on Alice (1s stun + 60s flat immunity on non-Eden).
        tracker.RegisterSuccessfulHit(
            new AbilityHit("Alice", "Slam", "m", ControlEffectType.Stun, 1, true, IsMeleeStyle: true),
            null, 0, now, ShardType.Default);

        // While immune the ready set loses Stun — a baseline shift, not an alert.
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(1), CancellationToken.None);
        Assert.Empty(alerts.Kinds);

        // Immunity expired (61s total) — Stun flips back to ready: one ping.
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(62), CancellationToken.None);
        Assert.Single(alerts.Kinds, AlertKind.CcReady);

        // Nothing changed on the next tick — no repeat.
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(63), CancellationToken.None);
        Assert.Single(alerts.Kinds);
    }

    [Fact]
    public async Task TickAsync_KeepsPreviousProfileWhenNewestTargetIsNonMember()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(new TargetEvent("TargetA", TargetMembership.Member), []),
            new ChatParseResult(new TargetEvent("Training Dummy", TargetMembership.NonMember), [])
        ]);
        var heraldClient = new FakeHeraldClient(
            new TargetProfile("TargetA", "Guild", "Hero", 50, "RR5L0", 12));
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            10,
            now,
            CancellationToken.None);
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            10,
            now.AddSeconds(1),
            CancellationToken.None);

        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal(1, heraldClient.CallCount);
    }

    [Fact]
    public async Task TickAsync_AdapterTargetWithoutChatLineStillResolves()
    {
        // Loop started mid-fight: no "you target" line ever arrives, but the
        // live adapter registry knows the selection — herald still resolves.
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["summary_target"] = "AdapterTarget"
            }
        };
        var capture = new FakeChatCaptureService("just some ambient text");
        var parser = new FakeChatEventParser(new ChatParseResult(null, []));
        var heraldClient = new FakeHeraldClient(
            new TargetProfile("AdapterTarget", "Guild", "Hero", 50, "RR5L0", 3));
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay,
            adapterValueSource: adapters);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            10,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(1, heraldClient.CallCount);
        Assert.Equal("AdapterTarget", overlay.LastSnapshot!.Target?.Name);
    }

    [Fact]
    public async Task TickAsync_StaleAdapterTargetDoesNotStealCcTimer()
    {
        // Live trace: 'You target [Dummy]' landed, but one summary_target poll
        // still carried the previous target — the stale emit flipped the name
        // back and the stun mention landed on the old player target.
        var now = DateTimeOffset.UtcNow;
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["summary_target"] = "Methasorc"
            }
        };
        var capture = new SequenceChatCaptureService(
        [
            "You target [Methasorc].",
            "You target [Level 50 Training Dummy].",
            "You cast a Stunning Bellow spell! Level 50 Training Dummy cannot seem to move!"
        ]);
        var parser = new AbilitiesChatEventParser(
        [
            new AbilityDefinition("Stunning Bellow", "i", 9, ControlEffectType.Stun)
        ]);
        var tracker = new RecordingCcImmunityTracker();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker,
            new RecordingOverlayRenderer(),
            adapterValueSource: adapters);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);
        // Adapter finally catches up with the real target.
        adapters.LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["summary_target"] = "Level 50 Training Dummy"
        };
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddMilliseconds(1400), CancellationToken.None);

        // Mention hit + broadcast synthesize — both must name the dummy.
        Assert.NotEmpty(tracker.RegisteredHits);
        Assert.All(tracker.RegisteredHits,
            h => Assert.Equal("Level 50 Training Dummy", h.TargetName));
    }

    [Fact]
    public async Task TickAsync_BareMissDoesNotRetractStyleTimer()
    {
        // "You miss" fires on every auto-swing — with no style resolving in
        // the same combat event it must not retract the Slam immunity that
        // just landed.
        var now = DateTimeOffset.UtcNow;
        var capture = new SequenceChatCaptureService(
        [
            "You target [Alice].",
            "You perform your Slam perfectly!",
            "You miss!"
        ]);
        var parser = new AbilitiesChatEventParser(
        [
            new AbilityDefinition("Slam", "m", 9, ControlEffectType.Stun)
        ]);
        var tracker = new RecordingCcImmunityTracker();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker, new RecordingOverlayRenderer());

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddMilliseconds(300), CancellationToken.None);
        // Next auto-swing whiffs 2.2s later — different combat event.
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(2.5), CancellationToken.None);

        Assert.Single(tracker.RegisteredHits);
        Assert.Empty(tracker.Retracted);
    }

    [Fact]
    public async Task TickAsync_SwingDeflectionPairedWithStyleRetracts()
    {
        // "You perform Slam perfectly" then "Alice evades your attack" in the
        // same combat event — the deflection legitimately undoes the timer.
        var now = DateTimeOffset.UtcNow;
        var capture = new SequenceChatCaptureService(
        [
            "You target [Alice].",
            "You perform your Slam perfectly!",
            "Alice evades your attack!"
        ]);
        var parser = new AbilitiesChatEventParser(
        [
            new AbilityDefinition("Slam", "m", 9, ControlEffectType.Stun)
        ]);
        var tracker = new RecordingCcImmunityTracker();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker, new RecordingOverlayRenderer());

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddMilliseconds(300), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddMilliseconds(400), CancellationToken.None);

        Assert.Single(tracker.RegisteredHits);
        var retraction = Assert.Single(tracker.Retracted);
        Assert.Contains(retraction.Names, n => n.Contains("Alice", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TickAsync_UnknownMembershipStillUsesHeraldForVerification()
    {
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            new TargetEvent("TargetA", TargetMembership.Unknown),
            []));
        var heraldClient = new FakeHeraldClient(
            new TargetProfile("TargetA", "Guild", "Hero", 50, "RR5L0", 12));
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            10,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(1, heraldClient.CallCount);
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
    }

    [Fact]
    public async Task TickAsync_KeepsLastPlayerWhenNewPlayerLookupFailsAndRetriesLater()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(new TargetEvent("TargetA", TargetMembership.Member), []),
            new ChatParseResult(new TargetEvent("TargetB", TargetMembership.Unknown), []),
            new ChatParseResult(new TargetEvent("TargetB", TargetMembership.Unknown), []),
            new ChatParseResult(new TargetEvent("TargetB", TargetMembership.Unknown), [])
        ]);
        // TargetB throws — a transient failure must keep the last player AND
        // still retry; a clean 'not a player' answer would not.
        var heraldClient = new NamedHeraldClient(
            new Dictionary<string, TargetProfile?>
            {
                ["TargetA"] = new TargetProfile("TargetA", "Guild", "Hero", 50, "RR5L0", 12)
            },
            faults: "TargetB");
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(5), CancellationToken.None);

        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal(2, heraldClient.CallCount);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(6), CancellationToken.None);

        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal(3, heraldClient.CallCount);
    }

    [Fact]
    public async Task TickAsync_DoesNotWaitForHeraldAndIgnoresLateOldTargetResponse()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(new TargetEvent("TargetA", TargetMembership.Member), []),
            new ChatParseResult(new TargetEvent("TargetB", TargetMembership.Member), []),
            new ChatParseResult(new TargetEvent("TargetB", TargetMembership.Member), [])
        ]);
        var heraldClient = new ControlledHeraldClient();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            10,
            now,
            CancellationToken.None);
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.Null(overlay.LastSnapshot.Target!.Class);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            10,
            now.AddSeconds(1),
            CancellationToken.None);
        Assert.Equal("TargetB", overlay.LastSnapshot!.Target?.Name);
        Assert.Null(overlay.LastSnapshot.Target!.Class);

        heraldClient.Complete("TargetA", new TargetProfile("TargetA", "Old", "Hero", 50, "RR1L0", 0));
        heraldClient.Complete("TargetB", new TargetProfile("TargetB", "New", "Hero", 50, "RR2L0", 0));

        for (var attempt = 0; attempt < 10 && overlay.LastSnapshot!.Target?.Guild is null; attempt++)
        {
            await Task.Delay(10);
            await orchestrator.TickAsync(
                new ScreenRegion(0, 0, 100, 30),
                ShardType.Eden,
                10,
                now.AddSeconds(2 + attempt),
                CancellationToken.None);
        }

        Assert.Equal("TargetB", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal("New", overlay.LastSnapshot.Target?.Guild);
    }

    [Fact]
    public async Task TickAsync_DisplaysCachedTargetBeforeHeraldLookupCompletes()
    {
        var now = DateTimeOffset.UtcNow;
        var cache = new MemoryTargetProfileCache();
        cache.Save(ShardType.Blackthorn, new TargetProfile("Teagan", "Cached Guild", "Minstrel", 50, "RR5L0", 42));
        var heraldClient = new ControlledHeraldClient();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            new FakeChatEventParser(new ChatParseResult(new TargetEvent("Teagan", TargetMembership.Member), [])),
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay,
            targetProfileCache: cache);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Blackthorn, 10, now, CancellationToken.None);

        Assert.Equal("Teagan", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal("Cached Guild", overlay.LastSnapshot.Target?.Guild);
        Assert.Equal("Minstrel", overlay.LastSnapshot.Target?.Class);
    }

    [Fact]
    public async Task TickAsync_DoesNotRevertToOlderVisibleTargetAfterOcrMiss()
    {
        var now = DateTimeOffset.UtcNow;
        var alice = new TargetEvent("Alice", TargetMembership.Member, 1);
        var bob = new TargetEvent("Bob", TargetMembership.Member, 1);
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(alice, [], VisibleTargetEvents: [alice]),
            new ChatParseResult(bob, [], VisibleTargetEvents: [alice, bob]),
            new ChatParseResult(alice, [], VisibleTargetEvents: [alice])
        ]);
        var heraldClient = new NamedHeraldClient(new Dictionary<string, TargetProfile?>
        {
            ["Alice"] = new TargetProfile("Alice", "Old", "Hero", 50, "RR1L0", 0),
            ["Bob"] = new TargetProfile("Bob", "New", "Hero", 50, "RR2L0", 0)
        });
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(2), CancellationToken.None);

        Assert.Equal("Bob", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal(2, heraldClient.CallCount);
    }

    [Fact]
    public async Task TickAsync_StaleTargetResurfacingAfterEvictionDoesNotFlipTarget()
    {
        // Live bug: the dedupe tracker forgets a name after 2 frames without its
        // line visible. When the stale "You target" line resurfaces afterwards
        // (OCR flicker, scrollback misread), it counts as brand-new — and since
        // the genuine current target is not *new*, the stale line wins the
        // switch even though it sits ABOVE the real target in the scrollback.
        var now = DateTimeOffset.UtcNow;
        var alice = new TargetEvent("Alice", TargetMembership.Member, 1);
        var bob = new TargetEvent("Bob", TargetMembership.Member, 1);
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(alice, [], VisibleTargetEvents: [alice]),   // click Alice
            new ChatParseResult(null, []),                                  // line gone (miss 1)
            new ChatParseResult(null, []),                                  // line gone (miss 2) → Alice forgotten
            new ChatParseResult(bob, [], VisibleTargetEvents: [bob]),       // click Bob
            new ChatParseResult(bob, [], VisibleTargetEvents: [alice, bob]) // stale Alice resurfaces above Bob
        ]);
        var heraldClient = new NamedHeraldClient(new Dictionary<string, TargetProfile?>
        {
            ["Alice"] = new TargetProfile("Alice", "Old", "Hero", 50, "RR1L0", 0),
            ["Bob"] = new TargetProfile("Bob", "New", "Hero", 50, "RR2L0", 0)
        });
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(2), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(3), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(4), CancellationToken.None);

        // The positionally-last mention is Bob — a resurfaced stale line above
        // it must never flip the target back.
        Assert.Equal("Bob", overlay.LastSnapshot!.Target?.Name);
    }

    [Fact]
    public async Task TickAsync_SkipsDuplicateHitsWithinSameTick()
    {
        var hit = new AbilityHit("TargetA", "Slam", "s", ControlEffectType.Stun, 5, true);
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(null, [hit, hit]));
        var heraldFactory = new FakeHeraldClientFactory(new FakeHeraldClient(null));
        var castCatalog = new FakeCastSpellCatalog();
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: DateTimeOffset.UtcNow,
            cancellationToken: CancellationToken.None);

        Assert.Single(tracker.RegisteredHits);
        Assert.Equal("Slam", tracker.RegisteredHits[0].AbilityName);
    }

    [Fact]
    public async Task TickAsync_RegistersOnlyNewAbilityOccurrencesAcrossVisibleFrames()
    {
        var now = DateTimeOffset.UtcNow;
        var first = new AbilityHit("TargetA", "Slam", "s", ControlEffectType.Stun, 5, true, 1);
        var second = first with { OccurrenceOrdinal = 2 };
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [first]),
            new ChatParseResult(null, [first]),
            new ChatParseResult(null, [first, second])
        ]);
        var tracker = new RecordingCcImmunityTracker();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker,
            new RecordingOverlayRenderer());

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(2), CancellationToken.None);

        Assert.Equal(2, tracker.RegisteredHits.Count);
        Assert.Equal([1, 2], tracker.RegisteredHits.Select(x => x.OccurrenceOrdinal));
    }

    [Fact]
    public async Task TickAsync_DoesNotLookupUnchangedCompleteTargetAgainImmediately()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            new TargetEvent("TargetA", IsMemberTarget: true),
            []));
        var heraldClient = new FakeHeraldClient(
            new TargetProfile("TargetA", "Guild", "Hero", 50, "RR5L0", 12));
        var heraldFactory = new FakeHeraldClientFactory(heraldClient);
        var castCatalog = new FakeCastSpellCatalog();
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now,
            cancellationToken: CancellationToken.None);
        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now.AddSeconds(5),
            cancellationToken: CancellationToken.None);

        Assert.Equal(1, heraldClient.CallCount);
    }

    [Fact]
    public async Task TickAsync_StartsCastBarWhenCastMetadataExists()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            null,
            [],
            new CastEvent(CastEventType.Started, "Fireball")));
        var heraldFactory = new FakeHeraldClientFactory(new FakeHeraldClient(null));
        var castCatalog = new FakeCastSpellCatalog(new CastSpellInfo("Fireball", 3, null));
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now,
            cancellationToken: CancellationToken.None);

        Assert.NotNull(overlay.LastSnapshot?.ActiveCast);
        Assert.Equal("Fireball", overlay.LastSnapshot!.ActiveCast!.SpellName);
        Assert.Equal(3, overlay.LastSnapshot.ActiveCast.TotalSeconds);
    }

    [Fact]
    public async Task TickAsync_NormalizesGenericSpellPhrasingBeforeLookup()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            null,
            [],
            new CastEvent(CastEventType.Started, "a Focusing Chant spell")));
        var heraldFactory = new FakeHeraldClientFactory(new FakeHeraldClient(null));
        var castCatalog = new FakeCastSpellCatalog(new CastSpellInfo("Focusing Chant", 3, null));
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now,
            cancellationToken: CancellationToken.None);

        Assert.NotNull(overlay.LastSnapshot?.ActiveCast);
        Assert.Equal("Focusing Chant", overlay.LastSnapshot!.ActiveCast!.SpellName);
    }

    [Fact]
    public async Task TickAsync_DoesNotRestartSameActiveCastAcrossTicks()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            null,
            [],
            new CastEvent(CastEventType.Started, "Fireball")));
        var heraldFactory = new FakeHeraldClientFactory(new FakeHeraldClient(null));
        var castCatalog = new FakeCastSpellCatalog(new CastSpellInfo("Fireball", 3, null));
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now,
            cancellationToken: CancellationToken.None);

        var firstStart = overlay.LastSnapshot!.ActiveCast!.StartedAtUtc;

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now.AddSeconds(1),
            cancellationToken: CancellationToken.None);

        Assert.Equal(firstStart, overlay.LastSnapshot!.ActiveCast!.StartedAtUtc);
    }

    [Fact]
    public async Task TickAsync_DoesNotRestartExpiredCastFromSameVisibleChatLine()
    {
        var now = DateTimeOffset.UtcNow;
        var castEvent = new CastEvent(CastEventType.Started, "Fireball", 1);
        var parser = new FakeChatEventParser(new ChatParseResult(
            null,
            [],
            castEvent,
            VisibleCastEvents: [castEvent]));
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(new CastSpellInfo("Fireball", 3, null)),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(4), CancellationToken.None);

        Assert.Null(overlay.LastSnapshot!.ActiveCast);
    }

    [Fact]
    public async Task TickAsync_StartsRepeatedCastWhenNewOccurrenceAppears()
    {
        var now = DateTimeOffset.UtcNow;
        var first = new CastEvent(CastEventType.Started, "Fireball", 1);
        var second = new CastEvent(CastEventType.Started, "Fireball", 2);
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], first, VisibleCastEvents: [first]),
            new ChatParseResult(null, [], first, VisibleCastEvents: [first]),
            new ChatParseResult(null, [], second, VisibleCastEvents: [first, second])
        ]);
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(new CastSpellInfo("Fireball", 3, null)),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(4), CancellationToken.None);
        Assert.Null(overlay.LastSnapshot!.ActiveCast);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(5), CancellationToken.None);

        Assert.NotNull(overlay.LastSnapshot!.ActiveCast);
        Assert.Equal(now.AddSeconds(5), overlay.LastSnapshot.ActiveCast!.StartedAtUtc);
    }

    [Fact]
    public async Task TickAsync_StartsRepeatedCastAfterTheOldLineLeavesTheOcrViewport()
    {
        var now = DateTimeOffset.UtcNow;
        var start = new CastEvent(CastEventType.Started, "Fireball", 1);
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], start, VisibleCastEvents: [start]),
            new ChatParseResult(null, [], null, VisibleCastEvents: []),
            new ChatParseResult(null, [], start, VisibleCastEvents: [start])
        ]);
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(new CastSpellInfo("Fireball", 3, null)),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(4), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(5), CancellationToken.None);

        Assert.Equal(now.AddSeconds(5), overlay.LastSnapshot!.ActiveCast!.StartedAtUtc);
    }

    [Fact]
    public async Task TickAsync_ClearsCastBarWhenInterrupted()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var heraldFactory = new FakeHeraldClientFactory(new FakeHeraldClient(null));
        var castCatalog = new FakeCastSpellCatalog(new CastSpellInfo("Fireball", 3, null));
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], new CastEvent(CastEventType.Started, "Fireball")),
            new ChatParseResult(null, [], new CastEvent(CastEventType.Interrupted, null))
        ]);
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now,
            cancellationToken: CancellationToken.None);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now.AddSeconds(1),
            cancellationToken: CancellationToken.None);

        Assert.Null(overlay.LastSnapshot!.ActiveCast);
    }

    [Fact]
    public async Task TickAsync_ClearsCastBarWhenCastCompletes()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var heraldFactory = new FakeHeraldClientFactory(new FakeHeraldClient(null));
        var castCatalog = new FakeCastSpellCatalog(new CastSpellInfo("Fireball", 3, null));
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], new CastEvent(CastEventType.Started, "Fireball")),
            new ChatParseResult(null, [], new CastEvent(CastEventType.Completed, "Fireball"))
        ]);
        var orchestrator = new GameLoopOrchestrator(capture, parser, castCatalog, heraldFactory, tracker, overlay);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now,
            cancellationToken: CancellationToken.None);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            resistPercent: 10,
            nowUtc: now.AddSeconds(1),
            cancellationToken: CancellationToken.None);

        Assert.Null(overlay.LastSnapshot!.ActiveCast);
    }

    [Fact]
    public async Task TickAsync_KeepsFallbackChatAndAcceptsStableStatsAfterTwoFrames()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new RegionAwareCaptureService();
        var savedStats = new List<CharacterStatsSnapshot>();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            new FakeChatEventParser(new ChatParseResult(null, [])),
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            new RecordingOverlayRenderer(),
            ocrWatchRegions: [new OcrWatchRegion("character-stats", "Character Stats", new ScreenRegion(20, 30, 140, 110))],
            activeCharacterName: "Rooy",
            saveCharacterStats: savedStats.Add);

        await orchestrator.TickAsync(new ScreenRegion(1, 2, 300, 100), ShardType.Eden, 10, now, CancellationToken.None);
        Assert.Empty(savedStats);
        await orchestrator.TickAsync(new ScreenRegion(1, 2, 300, 100), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);

        Assert.Equal(4, capture.Regions.Count);
        Assert.Equal([1, 20, 1, 20], capture.Regions.Select(x => x.X));
        Assert.Equal(2, capture.BeginBatchCount);
        Assert.Equal(2, capture.CompleteBatchCount);
        Assert.Single(savedStats);
        Assert.Equal(188, savedStats[0].Dexterity);
    }

    [Fact]
    public async Task TickAsync_PropagatesCancellationAndCompletesCaptureBatch()
    {
        var capture = new CancelingCaptureService();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            new FakeChatEventParser(new ChatParseResult(null, [])),
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            new RecordingOverlayRenderer());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.TickAsync(
            new ScreenRegion(1, 2, 300, 100),
            ShardType.Eden,
            10,
            DateTimeOffset.UtcNow,
            cancellation.Token));

        Assert.Equal(1, capture.BeginBatchCount);
        Assert.Equal(1, capture.CompleteBatchCount);
    }

    [Fact]
    public async Task TickAsync_InstantlyDisplaysPendingTargetNameBeforeHeraldCompletes()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(
            new TargetEvent("TargetA", TargetMembership.Member),
            []));
        var heraldClient = new ControlledHeraldClient();
        var overlay = new RecordingOverlayRenderer();
        var diagnostics = new RecordingResponseDiagnostics();
        var orchestrator = new GameLoopOrchestrator(
            capture,
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay,
            diagnostics: diagnostics);

        await orchestrator.TickAsync(
            new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden,
            10,
            now,
            CancellationToken.None);

        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.True(overlay.LastSnapshot.Target!.IsLoading);
        Assert.Equal(
            "TargetA\nLoading...",
            DesktopOverlayRenderer.BuildTargetText(
                overlay.LastSnapshot.Target,
                new Dictionary<string, string>()));

        Assert.Contains(diagnostics.Lines, l => l.Contains("[Timing] capture Chat:", StringComparison.Ordinal));
        Assert.Contains(diagnostics.Lines, l => l.Contains("[Timing] parse:", StringComparison.Ordinal));
        Assert.Contains(diagnostics.Lines, l => l.Contains("[Timing] render:", StringComparison.Ordinal));
        Assert.Contains(diagnostics.Lines, l => l.Contains("[Timing] tick:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TickAsync_CachedTargetIsNotLoadingAndHasFullDetails()
    {
        var now = DateTimeOffset.UtcNow;
        var cache = new MemoryTargetProfileCache();
        cache.Save(ShardType.Blackthorn, new TargetProfile("Teagan", "Cached Guild", "Minstrel", 50, "RR5L0", 42));
        var heraldClient = new ControlledHeraldClient();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            new FakeChatEventParser(new ChatParseResult(new TargetEvent("Teagan", TargetMembership.Member), [])),
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay,
            targetProfileCache: cache);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Blackthorn, 10, now, CancellationToken.None);

        Assert.Equal("Teagan", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal("Cached Guild", overlay.LastSnapshot.Target?.Guild);
        Assert.Equal("Minstrel", overlay.LastSnapshot.Target?.Class);
        Assert.False(overlay.LastSnapshot.Target!.IsLoading);
        Assert.DoesNotContain("Loading", DesktopOverlayRenderer.BuildTargetText(overlay.LastSnapshot.Target, new Dictionary<string, string>()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TickAsync_NonMemberTargetKeepsPreviousPlayerVisible()
    {
        var now = DateTimeOffset.UtcNow;
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(new TargetEvent("TargetA", TargetMembership.Member), []),
            new ChatParseResult(new TargetEvent("Training Dummy", TargetMembership.NonMember), [])
        ]);
        var heraldClient = new NamedHeraldClient(new Dictionary<string, TargetProfile?>
        {
            ["TargetA"] = new TargetProfile("TargetA", "Guild", "Hero", 50, "RR1L0", 0)
        });
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.False(overlay.LastSnapshot.Target!.IsLoading);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal("Hero", overlay.LastSnapshot.Target?.Class);
    }

    [Fact]
    public async Task TickAsync_FailedLookupClearsLoadingAndKeepsBareName()
    {
        var now = DateTimeOffset.UtcNow;
        var heraldClient = new NamedHeraldClient(new Dictionary<string, TargetProfile?>(), "TargetA");
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            new FakeChatEventParser(new ChatParseResult(new TargetEvent("TargetA", TargetMembership.Member), [])),
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);

        // A herald failure must not leave the overlay showing "Loading..."
        // forever — the bare name stays visible while retries back off.
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.False(overlay.LastSnapshot.Target!.IsLoading);
        Assert.Equal("TargetA", DesktopOverlayRenderer.BuildTargetText(overlay.LastSnapshot.Target, new Dictionary<string, string>()));
    }

    [Fact]
    public async Task TickAsync_GuildlessCompleteProfileDoesNotRequeryEveryThirtySeconds()
    {
        var now = DateTimeOffset.UtcNow;
        var heraldClient = new NamedHeraldClient(new Dictionary<string, TargetProfile?>
        {
            // Guildless but otherwise complete — many real players have no guild,
            // and re-querying them every 30s burns the herald rate budget.
            ["TargetA"] = new TargetProfile("TargetA", null, "Hero", 50, "RR1L0", 0)
        });
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            new FakeChatEventParser(new ChatParseResult(new TargetEvent("TargetA", TargetMembership.Member), [])),
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            new RecordingOverlayRenderer());

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);
        var callsAfterResolve = heraldClient.CallCount;
        Assert.True(callsAfterResolve > 0);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(40), CancellationToken.None);

        Assert.Equal(callsAfterResolve, heraldClient.CallCount);
    }

    [Fact]
    public async Task TickAsync_FixedCastBarUsesThreeSecondDuration()
    {
        var now = DateTimeOffset.UtcNow;
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], new CastEvent(CastEventType.Started, "MinstrelSpeed", 1))
        ]);
        var castCatalog = new FakeCastSpellCatalog(
            new CastSpellInfo("MinstrelSpeed", 3.0, null, IsFixedCastTime: true));
        var overlay = new RecordingOverlayRenderer();
        var stats = new CharacterStatsSnapshot(
            ShardType.Eden,
            "Test",
            100, 100, 400, 100, 100, 100, 100, 100,
            25, 10, now);

        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            castCatalog,
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay,
            loadCharacterStats: () => stats,
            dynamicCastSpeed: true);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);

        Assert.NotNull(overlay.LastSnapshot!.ActiveCast);
        Assert.Equal("MinstrelSpeed", overlay.LastSnapshot.ActiveCast!.SpellName);
        Assert.Equal(3.0, overlay.LastSnapshot.ActiveCast.TotalSeconds);
    }

    [Fact]
    public async Task TickAsync_AdjustableCastBarClampsAtTwoSeconds()
    {
        var now = DateTimeOffset.UtcNow;
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], new CastEvent(CastEventType.Started, "FireBolt", 1))
        ]);
        var castCatalog = new FakeCastSpellCatalog(
            new CastSpellInfo("FireBolt", 2.5, null));
        var overlay = new RecordingOverlayRenderer();
        var stats = new CharacterStatsSnapshot(
            ShardType.Eden,
            "Test",
            100, 100, 400, 100, 100, 100, 100, 100,
            25, 10, now);

        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            castCatalog,
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay,
            loadCharacterStats: () => stats,
            dynamicCastSpeed: true);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);

        Assert.NotNull(overlay.LastSnapshot!.ActiveCast);
        Assert.Equal("FireBolt", overlay.LastSnapshot.ActiveCast!.SpellName);
        Assert.Equal(2.0, overlay.LastSnapshot.ActiveCast.TotalSeconds);
    }

    [Fact]
    public async Task TickAsync_ContinuouslyVisibleStartLineStartsOneBar()
    {
        var now = DateTimeOffset.UtcNow;
        var start = new CastEvent(CastEventType.Started, "Bolt", 1);
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], start),
            new ChatParseResult(null, [], start),
            new ChatParseResult(null, [], start)
        ]);
        var castCatalog = new FakeCastSpellCatalog(new CastSpellInfo("Bolt", 2.5, null));
        var overlay = new RecordingOverlayRenderer();

        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            castCatalog,
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        var firstStartedAt = overlay.LastSnapshot!.ActiveCast!.StartedAtUtc;
        Assert.Equal("Bolt", overlay.LastSnapshot.ActiveCast.SpellName);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(0.5), CancellationToken.None);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1.0), CancellationToken.None);

        Assert.Equal(firstStartedAt, overlay.LastSnapshot!.ActiveCast!.StartedAtUtc);
    }

    [Fact]
    public async Task TickAsync_InterruptionPreventsOldStartLineFromRestarting()
    {
        var now = DateTimeOffset.UtcNow;
        var start = new CastEvent(CastEventType.Started, "Bolt", 1);
        var interrupt = new CastEvent(CastEventType.Interrupted, "Bolt", 1);
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], start),
            new ChatParseResult(null, [], VisibleCastEvents: [start, interrupt]),
            new ChatParseResult(null, [], start)
        ]);
        var castCatalog = new FakeCastSpellCatalog(new CastSpellInfo("Bolt", 2.5, null));
        var overlay = new RecordingOverlayRenderer();

        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            castCatalog,
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        Assert.NotNull(overlay.LastSnapshot!.ActiveCast);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(0.5), CancellationToken.None);
        Assert.Null(overlay.LastSnapshot!.ActiveCast);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1.0), CancellationToken.None);
        Assert.Null(overlay.LastSnapshot!.ActiveCast);
    }

    [Fact]
    public async Task TickAsync_GenuineRepeatedCastStartsSecondBarAfterCompletion()
    {
        var now = DateTimeOffset.UtcNow;
        var firstStart = new CastEvent(CastEventType.Started, "Bolt", 1);
        var complete = new CastEvent(CastEventType.Completed, "Bolt", 1);
        var secondStart = new CastEvent(CastEventType.Started, "Bolt", 2);
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(null, [], firstStart),
            new ChatParseResult(null, [], complete),
            new ChatParseResult(null, [], secondStart)
        ]);
        var castCatalog = new FakeCastSpellCatalog(new CastSpellInfo("Bolt", 2.5, null));
        var overlay = new RecordingOverlayRenderer();

        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            castCatalog,
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        var firstStartedAt = overlay.LastSnapshot!.ActiveCast!.StartedAtUtc;

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(0.5), CancellationToken.None);
        Assert.Null(overlay.LastSnapshot!.ActiveCast);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1.0), CancellationToken.None);
        Assert.NotNull(overlay.LastSnapshot!.ActiveCast);
        Assert.Equal("Bolt", overlay.LastSnapshot.ActiveCast!.SpellName);
        Assert.NotEqual(firstStartedAt, overlay.LastSnapshot.ActiveCast.StartedAtUtc);
    }

    [Fact]
    public async Task TickAsync_BareProfileForNonPlayer_KeepsLastResolvedPlayer()
    {
        // Eden's proxy answers 200 + JSON even for mob names — a name-only
        // profile must not wipe the last resolved player.
        var now = DateTimeOffset.UtcNow;
        var parser = new SequenceChatEventParser(
        [
            new ChatParseResult(new TargetEvent("TargetA", TargetMembership.Member), []),
            new ChatParseResult(new TargetEvent("grimwood willow", TargetMembership.Unknown), [])
        ]);
        var heraldClient = new NamedHeraldClient(new Dictionary<string, TargetProfile?>
        {
            ["TargetA"] = new TargetProfile("TargetA", "Guild", "Hero", 50, "RR1L0", 0),
            ["grimwood willow"] = new TargetProfile("grimwood willow", null, null, null, null, null)
        });
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(heraldClient),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now.AddSeconds(1), CancellationToken.None);
        Assert.Equal("TargetA", overlay.LastSnapshot!.Target?.Name);
        Assert.Equal("Hero", overlay.LastSnapshot.Target?.Class);
    }

    [Fact]
    public async Task TickAsync_CompletedCastWithRecast_AddsCooldown()
    {
        var now = DateTimeOffset.UtcNow;
        var castEvent = new CastEvent(CastEventType.Completed, "Cacophony", 1);
        var parser = new FakeChatEventParser(new ChatParseResult(
            null, [], castEvent, VisibleCastEvents: [castEvent]));
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(new CastSpellInfo("Cacophony", 2, null, RecastSeconds: 15)),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);

        var cooldown = Assert.Single(overlay.LastSnapshot!.Cooldowns!);
        Assert.Equal("Cacophony", cooldown.Name);
        Assert.True(cooldown.ReadyUtc > now.AddSeconds(10));
    }

    [Fact]
    public async Task TickAsync_RealmAbilityCastLine_PromotesToCooldown()
    {
        var now = DateTimeOffset.UtcNow;
        var castEvent = new CastEvent(CastEventType.Completed, "Purge", 1);
        var parser = new FakeChatEventParser(new ChatParseResult(
            null, [], castEvent, VisibleCastEvents: [castEvent]));
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay,
            realmAbilityCooldowns: new Dictionary<string, int> { ["Purge"] = 600 });

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);

        var cooldown = Assert.Single(overlay.LastSnapshot!.Cooldowns!);
        Assert.Equal("Purge", cooldown.Name);
        Assert.True(cooldown.ReadyUtc > now.AddMinutes(5));
    }

    [Fact]
    public async Task TickAsync_RealmAbilityCastLine_RomanSuffixResolvesCooldown()
    {
        var now = DateTimeOffset.UtcNow;
        // Live line: 'You cast a Purge II Spell!' - m_name carries the trained
        // level; the cooldown table keys the base name.
        var castEvent = new CastEvent(CastEventType.Completed, "Purge II", 1);
        var parser = new FakeChatEventParser(new ChatParseResult(
            null, [], castEvent, VisibleCastEvents: [castEvent]));
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay,
            realmAbilityCooldowns: new Dictionary<string, int> { ["Purge"] = 600 });

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);

        var cooldown = Assert.Single(overlay.LastSnapshot!.Cooldowns!);
        Assert.Equal("Purge II", cooldown.Name);
        Assert.True(cooldown.ReadyUtc > now.AddMinutes(5));
    }

    [Fact]
    public async Task TickAsync_CastedCc_BroadcastApplyGetsRealDuration()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        // Tick 1 targets the mob; tick 2 carries 'You cast a Stunning Bellow
        // spell!' + 'Level 50 Training Dummy cannot seem to move!' - the
        // pending cast converts the broadcast apply into a real-duration timer
        // (server table: Stunning Bellow = Stun, 9s).
        var targetResult = new ChatParseResult(
            new TargetEvent("Level 50 Training Dummy", TargetMembership.NonMember), []);
        var castEvent = new CastEvent(CastEventType.Completed, "Stunning Bellow", 1);
        var hitResult = new ChatParseResult(null, [], castEvent,
            VisibleCastEvents: [castEvent],
            BroadcastCcEvents: [new BroadcastCcEvent("Level 50 Training Dummy", ControlEffectType.Stun, true, 1)]);
        var parser = new FakeChatEventParser(targetResult);
        var tracker = new RecordingCcImmunityTracker();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker, new RecordingOverlayRenderer(),
            ccSpellIndex: new StubCcSpellIndex(new Dictionary<string, CcSpellInfo>(StringComparer.OrdinalIgnoreCase)
            {
                ["stunning bellow"] = new(ControlEffectType.Stun, 9)
            }));

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden, 10, now, CancellationToken.None);
        parser.NextResult = hitResult;
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Eden, 10, now.AddMilliseconds(300), CancellationToken.None);

        var hit = Assert.Single(tracker.RegisteredHits);
        Assert.Equal(9, hit.BaseDurationSeconds);
        Assert.Equal("Stunning Bellow", hit.AbilityName);
        Assert.Equal(ControlEffectType.Stun, hit.EffectType);
    }

    [Fact]
    public async Task TickAsync_AdapterDexterityDrivesCastSpeed()
    {
        // stats_dexterity from the memory adapter merges into the stats
        // snapshot — no OCR stats window needed for dynamic cast time.
        // dex 200 → (200-60)/600 = 23.3% reduction → 3s * 0.767 = 2.3s.
        var now = DateTimeOffset.UtcNow;
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["stats_dexterity"] = "200",
                ["stats_name"] = "Rooy"
            }
        };
        var castEvent = new CastEvent(CastEventType.Started, "Fireball", 1);
        var parser = new FakeChatEventParser(new ChatParseResult(
            null, [], castEvent, VisibleCastEvents: [castEvent]));
        var savedStats = new List<CharacterStatsSnapshot>();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            new FakeChatCaptureService("ignored"),
            parser,
            new FakeCastSpellCatalog(new CastSpellInfo("Fireball", 3, null)),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(),
            overlay,
            adapterValueSource: adapters,
            saveCharacterStats: savedStats.Add,
            dynamicCastSpeed: true);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30), ShardType.Eden, 10, now, CancellationToken.None);

        Assert.NotNull(overlay.LastSnapshot!.ActiveCast);
        Assert.Equal(2.3, overlay.LastSnapshot.ActiveCast!.TotalSeconds);
        var saved = Assert.Single(savedStats);
        Assert.Equal(200, saved.Dexterity);
    }

    [Fact]
    public async Task TickAsync_BroadcastCc_BadgesGroupMemberUntilExpire()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var apply = new ChatParseResult(null, [], BroadcastCcEvents:
            [new BroadcastCcEvent("Bobby", ControlEffectType.Stun, true, 1)]);
        var expire = new ChatParseResult(null, [], BroadcastCcEvents:
            [new BroadcastCcEvent("Bobby", ControlEffectType.Stun, false, 1)]);
        var parser = new FakeChatEventParser(apply);
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["group_name0"] = "Bobby",
                ["group_class0"] = "Hero",
                ["group_health0"] = "80"
            }
        };
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(), overlay,
            adapterValueSource: adapters);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);

        var bobby = Assert.Single(overlay.LastSnapshot!.ClientState!.GroupMembers);
        Assert.Equal(ControlEffectType.Stun, bobby.ActiveCc);

        parser.NextResult = expire;
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(2), CancellationToken.None);

        var cleared = Assert.Single(overlay.LastSnapshot!.ClientState!.GroupMembers);
        Assert.Null(cleared.ActiveCc);
    }

    [Fact]
    public async Task TickAsync_GroupIconCc_BadgesMemberWithoutChatLine()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(null, []));
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["group_name0"] = "Bobby",
                ["group_class0"] = "Hero",
                ["group_0icon5"] = "1161"
            }
        };
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(), overlay,
            adapterValueSource: adapters,
            ccIconIndex: new StubCcIconIndex(new Dictionary<int, ControlEffectType> { [1161] = ControlEffectType.Stun }));

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);

        var bobby = Assert.Single(overlay.LastSnapshot!.ClientState!.GroupMembers);
        Assert.Equal(ControlEffectType.Stun, bobby.ActiveCc);

        // icon disappears -> badge clears on the next tick, no expire message needed
        adapters.LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["group_name0"] = "Bobby",
            ["group_class0"] = "Hero"
        };
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(1), CancellationToken.None);

        var cleared = Assert.Single(overlay.LastSnapshot!.ClientState!.GroupMembers);
        Assert.Null(cleared.ActiveCc);
    }

    [Fact]
    public async Task TickAsync_SelfIconCc_SetsBannerWithoutChatLine()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(null, []));
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["self_effect0"] = "Stunned",
                ["self_effect_icon0"] = "1161"
            }
        };
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(), overlay,
            adapterValueSource: adapters,
            ccIconIndex: new StubCcIconIndex(new Dictionary<int, ControlEffectType> { [1161] = ControlEffectType.Stun }));

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);

        Assert.Equal(ControlEffectType.Stun, overlay.LastSnapshot!.SelfCc?.Effect);

        adapters.LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(1), CancellationToken.None);

        Assert.Null(overlay.LastSnapshot!.SelfCc);
    }

    [Fact]
    public async Task TickAsync_SelfIconCc_ExpiryWhileIconStillUp_RebadgesWithoutNre()
    {
        // Regression: the 90s banner expiry cleared _selfCc but not
        // _selfCcFromIcon, so ApplySelfIconCc dereferenced _selfCc! on the
        // next tick — the repeated NRE that auto-stopped live sessions.
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(null, []));
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["self_effect0"] = "Stunned",
                ["self_effect_icon0"] = "1161"
            }
        };
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(), overlay,
            adapterValueSource: adapters,
            ccIconIndex: new StubCcIconIndex(new Dictionary<int, ControlEffectType> { [1161] = ControlEffectType.Stun }));

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);
        Assert.Equal(ControlEffectType.Stun, overlay.LastSnapshot!.SelfCc?.Effect);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(91), CancellationToken.None);

        Assert.Equal(ControlEffectType.Stun, overlay.LastSnapshot!.SelfCc?.Effect);
    }

    [Fact]
    public async Task TickAsync_SelfIconCc_ChatApplyStaysAuthoritative()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var apply = new ChatParseResult(null, [], SelfCcEvents:
            [new SelfCcEvent(ControlEffectType.Mezz, 1)]);
        var parser = new FakeChatEventParser(apply);
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["self_effect0"] = "Stunned",
                ["self_effect_icon0"] = "1161"
            }
        };
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(), overlay,
            adapterValueSource: adapters,
            ccIconIndex: new StubCcIconIndex(new Dictionary<int, ControlEffectType> { [1161] = ControlEffectType.Stun }));

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);

        // chat said mez; icon says stun — chat wins, and a vanished icon must
        // not clear the chat-confirmed banner
        Assert.Equal(ControlEffectType.Mezz, overlay.LastSnapshot!.SelfCc?.Effect);

        adapters.LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(1), CancellationToken.None);

        Assert.Equal(ControlEffectType.Mezz, overlay.LastSnapshot!.SelfCc?.Effect);
    }

    [Fact]
    public async Task TickAsync_SelfCc_ChatBannerClearsWhenPolledStripHasNoIcon()
    {
        // Chat said "you are stunned" but the expire line scrolled off; a
        // polled effects strip showing no CC icon for 2 ticks ends the banner
        // instead of sitting on the 90s cap.
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var apply = new ChatParseResult(null, [], SelfCcEvents:
            [new SelfCcEvent(ControlEffectType.Stun, 1)]);
        var parser = new FakeChatEventParser(apply);
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["self_effects_polled"] = "1"
            }
        };
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(), overlay,
            adapterValueSource: adapters,
            ccIconIndex: new StubCcIconIndex(new Dictionary<int, ControlEffectType> { [1161] = ControlEffectType.Stun }));

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);
        Assert.Equal(ControlEffectType.Stun, overlay.LastSnapshot!.SelfCc?.Effect);

        // Tick 2: empty polled strip, banner only 1.6s old — first miss.
        parser.NextResult = new ChatParseResult(null, []);
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(1.6), CancellationToken.None);
        Assert.Equal(ControlEffectType.Stun, overlay.LastSnapshot!.SelfCc?.Effect);

        // Tick 3: second consecutive miss — banner clears.
        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now.AddSeconds(3), CancellationToken.None);
        Assert.Null(overlay.LastSnapshot!.SelfCc);
    }

    [Fact]
    public async Task TickAsync_SelfCc_ChatBannerSurvivesWhenStripNotPolled()
    {
        // Without the polled sentinel (stats-mem off / unbound) an empty
        // effect list must NOT clear a chat-confirmed banner.
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var apply = new ChatParseResult(null, [], SelfCcEvents:
            [new SelfCcEvent(ControlEffectType.Stun, 1)]);
        var parser = new FakeChatEventParser(apply);
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(), overlay,
            adapterValueSource: adapters,
            ccIconIndex: new StubCcIconIndex(new Dictionary<int, ControlEffectType> { [1161] = ControlEffectType.Stun }));

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);
        parser.NextResult = new ChatParseResult(null, []);
        for (var i = 1; i <= 3; i++)
        {
            await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
                ShardType.Default, 0, now.AddSeconds(i * 2), CancellationToken.None);
        }
        Assert.Equal(ControlEffectType.Stun, overlay.LastSnapshot!.SelfCc?.Effect);
    }

    [Fact]
    public async Task TickAsync_SelfIconCc_NearsightSetsBanner()
    {
        // Nearsight is the weakest CC tier — the old severity baseline made a
        // lone nearsight icon unreachable (1 > 1 fails).
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        var parser = new FakeChatEventParser(new ChatParseResult(null, []));
        var adapters = new FakeAdapterValueSource
        {
            LatestAdapterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["self_effect0"] = "Nearsighted",
                ["self_effect_icon0"] = "2267"
            }
        };
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            new RecordingCcImmunityTracker(), overlay,
            adapterValueSource: adapters,
            ccIconIndex: new StubCcIconIndex(new Dictionary<int, ControlEffectType> { [2267] = ControlEffectType.Nearsight }));

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);

        Assert.Equal(ControlEffectType.Nearsight, overlay.LastSnapshot!.SelfCc?.Effect);
    }

    [Fact]
    public async Task TickAsync_BroadcastStunOnTarget_SynthesizesTimer()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        // Target line first, then a broadcast stun apply on that same name —
        // we never saw the cast, but the broadcast confirms the CC landed.
        var parser = new FakeChatEventParser(new ChatParseResult(
            new TargetEvent("Alice", IsMemberTarget: true),
            [],
            BroadcastCcEvents: [new BroadcastCcEvent("Alice", ControlEffectType.Stun, true, 1)]));
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker, overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);

        var hit = Assert.Single(tracker.RegisteredHits);
        Assert.Equal("Alice", hit.TargetName);
        Assert.Equal(ControlEffectType.Stun, hit.EffectType);
    }

    [Fact]
    public async Task TickAsync_BroadcastStunOnGroupmate_SynthesizesNothing()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new FakeChatCaptureService("ignored");
        // Broadcast apply on a DIFFERENT name — a groupmate's stun must not
        // create a target immunity timer.
        var parser = new FakeChatEventParser(new ChatParseResult(
            new TargetEvent("Alice", IsMemberTarget: true),
            [],
            BroadcastCcEvents: [new BroadcastCcEvent("Bobby", ControlEffectType.Stun, true, 1)]));
        var tracker = new RecordingCcImmunityTracker();
        var overlay = new RecordingOverlayRenderer();
        var orchestrator = new GameLoopOrchestrator(
            capture, parser, new FakeCastSpellCatalog(),
            new FakeHeraldClientFactory(new FakeHeraldClient(null)),
            tracker, overlay);

        await orchestrator.TickAsync(new ScreenRegion(0, 0, 100, 30),
            ShardType.Default, 0, now, CancellationToken.None);

        Assert.Empty(tracker.RegisteredHits);
    }

    private sealed class FakeChatCaptureService : IChatCaptureService
    {
        private readonly string _text;

        public FakeChatCaptureService(string text)
        {
            _text = text;
        }

        public Task<string> CaptureChatTextAsync(ScreenRegion region, CancellationToken cancellationToken)
        {
            return Task.FromResult(_text);
        }
    }

    private sealed class SequenceChatCaptureService : IChatCaptureService
    {
        private readonly Queue<string> _frames;

        public SequenceChatCaptureService(IEnumerable<string> frames)
        {
            _frames = new Queue<string>(frames);
        }

        public Task<string> CaptureChatTextAsync(ScreenRegion region, CancellationToken cancellationToken)
        {
            return Task.FromResult(_frames.Count > 0 ? _frames.Dequeue() : string.Empty);
        }
    }

    private sealed class FakeAdapterValueSource : IAdapterValueSource
    {
        public IReadOnlyDictionary<string, string> LatestAdapterValues { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RegionAwareCaptureService : IChatCaptureService, IOcrCaptureBatchDiagnostics
    {
        public List<ScreenRegion> Regions { get; } = [];
        public int BeginBatchCount { get; private set; }
        public int CompleteBatchCount { get; private set; }

        public void BeginCaptureBatch() => BeginBatchCount++;
        public void CompleteCaptureBatch() => CompleteBatchCount++;

        public Task<string> CaptureChatTextAsync(ScreenRegion region, CancellationToken cancellationToken)
        {
            Regions.Add(region);
            return Task.FromResult(region.X == 20
                ? "Str: 150 Con: 125 Dex: 188 Qui: 135 Int: 195 Cha: 190 Pie: 135 Emp: 135"
                : "You target [Training Dummy].");
        }
    }

    private sealed class CancelingCaptureService : IChatCaptureService, IOcrCaptureBatchDiagnostics
    {
        public int BeginBatchCount { get; private set; }
        public int CompleteBatchCount { get; private set; }

        public void BeginCaptureBatch() => BeginBatchCount++;
        public void CompleteCaptureBatch() => CompleteBatchCount++;

        public Task<string> CaptureChatTextAsync(ScreenRegion region, CancellationToken cancellationToken) =>
            Task.FromCanceled<string>(cancellationToken);
    }

    private sealed class FakeChatEventParser : IChatEventParser
    {
        private ChatParseResult _result;

        public FakeChatEventParser(ChatParseResult result)
        {
            _result = result;
        }

        public ChatParseResult NextResult { set => _result = value; }

        public ChatParseResult Parse(string ocrText, string? fallbackTargetName = null)
        {
            return _result;
        }
    }

    private sealed class StubCcIconIndex : ICcIconIndex
    {
        private readonly IReadOnlyDictionary<int, ControlEffectType> _map;

        public StubCcIconIndex(IReadOnlyDictionary<int, ControlEffectType> map)
        {
            _map = map;
        }

        public ControlEffectType? Resolve(int iconId)
        {
            return _map.TryGetValue(iconId, out var effect) ? effect : null;
        }
    }

    private sealed class StubCcSpellIndex : ICcSpellIndex
    {
        private readonly IReadOnlyDictionary<string, CcSpellInfo> _map;

        public StubCcSpellIndex(IReadOnlyDictionary<string, CcSpellInfo> map)
        {
            _map = map;
        }

        public CcSpellInfo? Resolve(string spellName)
        {
            return _map.TryGetValue(spellName, out var info) ? info : null;
        }
    }

    private sealed class RecordingAlertSound : IAlertSound
    {
        public List<AlertKind> Kinds { get; } = [];
        public void Play(AlertKind kind) => Kinds.Add(kind);
    }

    private sealed class FakeHeraldClientFactory : IHeraldClientFactory
    {
        private readonly IHeraldClient _client;

        public FakeHeraldClientFactory(IHeraldClient client)
        {
            _client = client;
        }

        public IHeraldClient Resolve(ShardType shardType)
        {
            return _client;
        }
    }

    private sealed class FakeHeraldClient : IHeraldClient
    {
        private readonly TargetProfile? _profile;

        public FakeHeraldClient(TargetProfile? profile)
        {
            _profile = profile;
        }

        public int CallCount { get; private set; }

        public Task<TargetProfile?> GetTargetProfileAsync(string targetName, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_profile);
        }
    }

    private sealed class ControlledHeraldClient : IHeraldClient
    {
        private readonly Dictionary<string, TaskCompletionSource<TargetProfile?>> _requests =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<TargetProfile?> GetTargetProfileAsync(string targetName, CancellationToken cancellationToken)
        {
            var request = new TaskCompletionSource<TargetProfile?>();
            _requests[targetName] = request;
            return request.Task;
        }

        public void Complete(string targetName, TargetProfile? profile)
        {
            _requests[targetName].TrySetResult(profile);
        }
    }

    private sealed class MemoryTargetProfileCache : ITargetProfileCache
    {
        private readonly Dictionary<(ShardType Shard, string Name), TargetProfile> _profiles = [];

        public TargetProfile? Load(ShardType shardType, string targetName)
        {
            _profiles.TryGetValue((shardType, targetName.Trim().ToLowerInvariant()), out var profile);
            return profile;
        }

        public void Save(ShardType shardType, TargetProfile profile)
        {
            _profiles[(shardType, profile.Name.Trim().ToLowerInvariant())] = profile;
        }

        public void Delete(ShardType shardType, string targetName)
        {
            _profiles.Remove((shardType, targetName.Trim().ToLowerInvariant()));
        }
    }

    private sealed class NamedHeraldClient : IHeraldClient
    {
        private readonly IReadOnlyDictionary<string, TargetProfile?> _profiles;
        private readonly HashSet<string> _faults;

        public NamedHeraldClient(IReadOnlyDictionary<string, TargetProfile?> profiles, params string[] faults)
        {
            _profiles = profiles;
            _faults = new HashSet<string>(faults, StringComparer.OrdinalIgnoreCase);
        }

        public int CallCount { get; private set; }

        public Task<TargetProfile?> GetTargetProfileAsync(string targetName, CancellationToken cancellationToken)
        {
            CallCount++;
            if (_faults.Contains(targetName))
            {
                throw new HttpRequestException("simulated herald failure");
            }
            _profiles.TryGetValue(targetName, out var profile);
            return Task.FromResult(profile);
        }
    }

    private sealed class FakeCastSpellCatalog : ICastSpellCatalog
    {
        private readonly Dictionary<string, CastSpellInfo> _entries = new(StringComparer.OrdinalIgnoreCase);

        public FakeCastSpellCatalog(params CastSpellInfo[] entries)
        {
            foreach (var entry in entries)
            {
                _entries[entry.SpellName] = entry;
            }
        }

        public CastSpellInfo? FindBySpellName(string spellName)
        {
            _entries.TryGetValue(spellName, out var info);
            return info;
        }
    }

    private sealed class SequenceChatEventParser : IChatEventParser
    {
        private readonly Queue<ChatParseResult> _results;

        public SequenceChatEventParser(IEnumerable<ChatParseResult> results)
        {
            _results = new Queue<ChatParseResult>(results);
        }

        public ChatParseResult Parse(string ocrText, string? fallbackTargetName = null)
        {
            return _results.Count > 0 ? _results.Dequeue() : new ChatParseResult(null, []);
        }
    }

    private sealed class RecordingCcImmunityTracker : ICcImmunityTracker
    {
        public List<AbilityHit> RegisteredHits { get; } = [];
        public List<(List<string> Names, TimeSpan MaxAge)> Retracted { get; } = [];

        public void RegisterSuccessfulHit(AbilityHit hit, string? targetClass, int resistPercent, DateTimeOffset nowUtc,
            ShardType shard = ShardType.Default)
        {
            RegisteredHits.Add(hit);
        }

        public void RetractFreshEntries(IEnumerable<string> targetNames, DateTimeOffset nowUtc, TimeSpan maxAge)
        {
            Retracted.Add((targetNames.ToList(), maxAge));
        }

        public IReadOnlyCollection<CcTimerEntry> GetActiveTimers(DateTimeOffset nowUtc)
        {
            return [];
        }
    }

    private sealed class RecordingOverlayRenderer : IOverlayRenderer
    {
        public OverlaySnapshot? LastSnapshot { get; private set; }

        public Task RenderAsync(OverlaySnapshot snapshot, CancellationToken cancellationToken)
        {
            LastSnapshot = snapshot;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingResponseDiagnostics : IResponseDiagnostics
    {
        public List<string> Lines { get; } = [];

        public void Log(string message)
        {
            Lines.Add(message);
        }
    }
}
