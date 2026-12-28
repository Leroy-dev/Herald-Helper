using System.Net;
using HeraldHelper.Infrastructure.Herald;

namespace HeraldHelper.Tests;

public sealed class BlackthornHeraldClientTests
{
    [Fact]
    public async Task GetTargetProfileAsync_ParsesGameLiveJson()
    {
        // Shape captured live from https://game-live.blackthorn-daoc.com/api/player/Rafju
        const string json = """
            {"name":"Rafju","lastname":null,"guild":"Welfare Boomers","realm":"Hibernia","realmID":3,
             "race":"Lurikeen","raceID":12,"class":"Mentalist","classID":42,"level":50,
             "realmPoints":1531243,"realmRank":"6L7","killsAlbionPlayers":2711,"killsMidgardPlayers":3350,
             "killsHiberniaPlayers":0,"killsAlbionDeathBlows":617,"killsMidgardDeathBlows":690,
             "killsHiberniaDeathBlows":0,"killsAlbionSolo":170,"killsMidgardSolo":164,"killsHiberniaSolo":0,
             "pvpDeaths":100,"lastweekrps":0,"currentweekrps":0,"lastmonthrps":0,"currentmonthrps":0,
             "lastmonthdeathspvp":0,"currentmonthdeathspvp":0,"lastweekdeathspvp":0,"currentweekdeathspvp":0}
            """;

        using var httpClient = new HttpClient(new StubHandler(json));
        var client = new BlackthornHeraldClient(httpClient);

        var profile = await client.GetTargetProfileAsync("Rafju", CancellationToken.None);

        Assert.NotNull(profile);
        Assert.Equal("Rafju", profile.Name);
        Assert.Equal("Welfare Boomers", profile.Guild);
        Assert.Equal("Mentalist", profile.Class);
        Assert.Equal(50, profile.Level);
        Assert.Equal("6L7", profile.RealmRank);
        Assert.Equal(334, profile.SoloKills);
    }

    [Fact]
    public async Task GetTargetProfileAsync_GuildlessPlayerKeepsNullGuild()
    {
        const string json = """
            {"name":"Hibard","lastname":null,"guild":null,"realm":"Albion","realmID":1,
             "race":"Avalonian","raceID":2,"class":"Fighter","classID":14,"level":1,
             "realmPoints":0,"realmRank":"1L0","killsAlbionPlayers":0,"killsMidgardPlayers":0,
             "killsHiberniaPlayers":0,"killsAlbionDeathBlows":0,"killsMidgardDeathBlows":0,
             "killsHiberniaDeathBlows":0,"killsAlbionSolo":0,"killsMidgardSolo":0,"killsHiberniaSolo":0,
             "pvpDeaths":0,"lastweekrps":0,"currentweekrps":0,"lastmonthrps":0,"currentmonthrps":0,
             "lastmonthdeathspvp":0,"currentmonthdeathspvp":0,"lastweekdeathspvp":0,"currentweekdeathspvp":0}
            """;

        using var httpClient = new HttpClient(new StubHandler(json));
        var client = new BlackthornHeraldClient(httpClient);

        var profile = await client.GetTargetProfileAsync("Hibard", CancellationToken.None);

        Assert.NotNull(profile);
        Assert.Null(profile.Guild);
        Assert.Equal("Fighter", profile.Class);
        Assert.Equal(1, profile.Level);
        Assert.Equal("1L0", profile.RealmRank);
    }

    private sealed class StubHandler(string responseBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody)
            });
        }
    }
}
