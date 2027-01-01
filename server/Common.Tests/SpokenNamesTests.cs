using VRCX.Common.Features.Voice;

namespace VRCX.Common.Tests;

public sealed class SpokenNamesTests
{
    private static readonly string[] Names = ["Alex", "Alexandra", "Zoë_Bear", "𝓕𝓪𝓷𝓬𝔂", "さくら", "Sam", "Sam!", "~~", "Pax❤", "Rin54321", "Rin22", "Spring"];

    [Test]
    [Arguments("pax", "name", "Pax❤")]
    [Arguments("rin", "part", "Rin54321|Rin22")]
    [Arguments("alex", "name", "Alex")]
    [Arguments("zoe bear", "name", "Zoë_Bear")]
    [Arguments("fancy", "name", "𝓕𝓪𝓷𝓬𝔂")]
    [Arguments("さくら", "name", "さくら")]
    [Arguments("andra", "part", "Alexandra")]
    [Arguments("alexandria", "similar", "Alexandra")]
    [Arguments("sam", "name", "Sam|Sam!")]
    public async Task A_name_as_heard_finds_the_closest_way_it_fits(string said, string matchedOn, string expected)
    {
        var match = SpokenNames.Find(said, Names, n => n);

        await Assert.That(string.Join("|", match.Rows)).IsEqualTo(expected);
        await Assert.That(match.MatchedOn).IsEqualTo(matchedOn);
    }

    [Test]
    [Arguments("nuck")]
    [Arguments("nuke")]
    [Arguments("n u k e")]
    public async Task Friend_sound_matches_keep_ties_and_do_not_apply_to_avatar_names(string heard)
    {
        string[] names = ["Nuc❤", "Nuk22", "Knuckle", "Nick"];
        var match = SpokenNames.Find(heard, names, n => n, spokenFriend: true);
        await Assert.That(string.Join("|", match.Rows)).IsEqualTo("Nuc❤|Nuk22");
        await Assert.That(match.MatchedOn).IsEqualTo("similar");
        await Assert.That(SpokenNames.Find(heard, names, n => n).Rows.Contains("Nuc❤")).IsFalse();
    }

    // Too short for a part of a name, unlike all of them, or nothing that can be said.
    [Test]
    [Arguments("al")]
    [Arguments("Bartholomew")]
    [Arguments("?!")]
    public async Task What_fits_no_name_finds_nobody(string said)
    {
        var match = SpokenNames.Find(said, Names, n => n);

        await Assert.That(match.Rows).IsEmpty();
        await Assert.That(match.MatchedOn).IsNull();
    }
}
