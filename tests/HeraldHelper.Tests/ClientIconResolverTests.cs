using HeraldHelper.Desktop;
using HeraldHelper.Domain.Enums;

namespace HeraldHelper.Tests;

public sealed class ClientIconResolverTests
{
    [Theory]
    [InlineData(53, "blackthorn/spells/spl_0.bmp")]
    [InlineData(206, "blackthorn/spells/spl_200.bmp")]
    [InlineData(502, "blackthorn/styles/cbt_500.bmp")]
    [InlineData(950, "blackthorn/weapons/wpn_900.bmp")]
    [InlineData(1250, "blackthorn/items/itm_1200.bmp")]
    [InlineData(1650, "blackthorn/skills/skl_1600.bmp")]
    [InlineData(1750, "blackthorn/weapons/wpn_1700.bmp")]
    [InlineData(1850, "blackthorn/spells/spl_1800.bmp")]
    public void SheetForBaseIconId_MapsClientRanges(int baseIconId, string expected)
    {
        Assert.Equal(expected, ClientIconResolver.SheetForBaseIconId(baseIconId));
    }

    [Fact]
    public void Find_Blackthorn_ResolvesAdapterIconIdThroughGamedataTable()
    {
        // group_0icon0 = 392 observed live on Blackthorn — icons.csv row 392
        // has baseIconId 53 → spl_0.bmp cell 53.
        var sprite = ClientIconResolver.Find(392, ShardType.Blackthorn);

        Assert.NotNull(sprite);
        Assert.Equal("blackthorn/spells/spl_0.bmp", sprite.SpriteSheet);
        Assert.Equal(3, sprite.X); // cell 53 → col 3, row 5
        Assert.Equal(5, sprite.Y);
    }

    [Fact]
    public void Find_Blackthorn_UnknownId_ReturnsNull()
    {
        Assert.Null(ClientIconResolver.Find(-1, ShardType.Blackthorn));
        Assert.Null(ClientIconResolver.Find(999999, ShardType.Blackthorn));
    }

    [Fact]
    public void Find_NonBlackthorn_UsesEdenCharplanCatalog()
    {
        // Eden path is unchanged — dispatch must not touch the BT table.
        Assert.Equal(
            IconCatalog.FindBestForSpell(392),
            ClientIconResolver.Find(392, ShardType.Eden));
    }
}
