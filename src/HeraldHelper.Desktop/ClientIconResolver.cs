using System.Globalization;
using System.IO;
using HeraldHelper.Domain.Enums;
using HeraldHelper.Domain.Models;

namespace HeraldHelper.Desktop;

/// <summary>
/// Shard-aware resolution of the client's bare icon ids (group_*, self_effect,
/// mini_pet_effect adapters) to sprite refs.
///
/// Eden: ids are charplan requestedIconIds → <see cref="IconCatalog"/>.
/// Blackthorn: ids are gamedata.mpk icons.csv row IDs → baseIconId, which is
/// a class*100+cell index into the client's icon sheets. Sheet prefix follows
/// the baseIconId range, matching the files shipped under
/// data/blackthorn-charplan/assets/icons/ (copied from the client's icons dir):
///   0-499 spl_, 500-899 cbt_, 900-1199 wpn_, 1200-1599 itm_,
///   1600-1699 skl_, 1700-1799 wpn_, 1800+ spl_.
/// </summary>
internal static class ClientIconResolver
{
    private static readonly Lazy<IReadOnlyDictionary<int, int>> BtBaseIcons = new(LoadBtBaseIcons);

    public static IconSpriteRef? Find(int iconId, ShardType shard) =>
        shard == ShardType.Blackthorn ? FindBlackthorn(iconId) : IconCatalog.FindBestForSpell(iconId);

    private static IconSpriteRef? FindBlackthorn(int iconId)
    {
        if (iconId <= 0 || !BtBaseIcons.Value.TryGetValue(iconId, out var baseIconId) || baseIconId < 0)
        {
            return null;
        }

        var sheet = SheetForBaseIconId(baseIconId);
        if (sheet is null)
        {
            return null;
        }

        var cell = baseIconId % 100;
        return new IconSpriteRef(sheet, cell % 10, cell / 10, 32, 32, 0, 0);
    }

    /// <summary>Sheet path relative to assets/icons, or null outside known ranges.</summary>
    internal static string? SheetForBaseIconId(int baseIconId)
    {
        var cls = baseIconId / 100 * 100;
        var (dir, prefix) = cls switch
        {
            < 500 => ("spells", "spl"),
            < 900 => ("styles", "cbt"),
            < 1200 => ("weapons", "wpn"),
            < 1600 => ("items", "itm"),
            < 1700 => ("skills", "skl"),
            < 1800 => ("weapons", "wpn"),
            _ => ("spells", "spl"),
        };
        return $"blackthorn/{dir}/{prefix}_{cls}.bmp";
    }

    private static IReadOnlyDictionary<int, int> LoadBtBaseIcons()
    {
        var result = new Dictionary<int, int>();
        var root = HeraldHelper.Infrastructure.Casting.DataPaths.FindDirectory("blackthorn-tables");
        var path = root is null ? null : Path.Combine(root, "icons.csv");
        if (path is null || !File.Exists(path))
        {
            return result;
        }

        foreach (var line in File.ReadLines(path).Skip(2))
        {
            var fields = line.Split(',');
            if (fields.Length > 2 &&
                int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) &&
                int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var baseIconId))
            {
                result.TryAdd(id, baseIconId);
            }
        }
        return result;
    }
}
