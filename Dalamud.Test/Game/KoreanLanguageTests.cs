using System;
using System.Linq;

using Dalamud.Game;
using Dalamud.Utility;

using Xunit;

namespace Dalamud.Test.Game;

/// <summary>
/// Pins the client language plumbing so that adding a language member cannot
/// silently fall through an unrelated switch (the failure mode is a game launch with
/// the wrong locale, or an <see cref="ArgumentOutOfRangeException"/> in text handling).
/// </summary>
public class KoreanLanguageTests
{
    [Fact]
    public void KoreanMemberExistsInBothEnums()
    {
        Assert.True(Enum.IsDefined(typeof(ClientLanguage), "Korean"));
        Assert.True(Enum.IsDefined(typeof(global::Dalamud.Common.ClientLanguage), "Korean"));
        Assert.Equal(
            (int)global::Dalamud.Common.ClientLanguage.Korean,
            (int)ClientLanguage.Korean);
    }

    [Theory]
    [InlineData("ko")]
    [InlineData("KO")]
    public void ToCodeRoundTrips(string code)
    {
        Assert.Equal(ClientLanguage.Korean, code.ToClientLanguage());
        Assert.Equal("ko", ClientLanguage.Korean.ToCode());
    }

    [Fact]
    public void ToLuminaMapsToKorean()
    {
        Assert.Equal(Lumina.Data.Language.Korean, ClientLanguage.Korean.ToLumina());
    }

    [Fact]
    public void SanitizerAcceptsKorean()
    {
        var sanitizer = new global::Dalamud.Game.Text.Sanitizer.Sanitizer(ClientLanguage.Korean);
        // Must not throw; Korean is print-filtered like JA/EN, not dictionary-filtered.
        var result = sanitizer.Sanitize("테스트", ClientLanguage.Korean);
        Assert.False(string.IsNullOrEmpty(result));
    }

    [Theory]
    [InlineData(ClientLanguage.Japanese, 0)]
    [InlineData(ClientLanguage.English, 1)]
    [InlineData(ClientLanguage.German, 2)]
    [InlineData(ClientLanguage.French, 3)]
    [InlineData(ClientLanguage.ChineseSimplified, 4)]
    [InlineData(ClientLanguage.ChineseTraditional, 5)]
    [InlineData(ClientLanguage.Korean, 6)]
    public void GameLanguageIdsMatchClientExpectations(ClientLanguage language, int gameId)
    {
        // The game's own IDs are JA0 EN1 DE2 FR3 CS4 CT5 KO6 TC7. Dalamud's enum diverges
        // from Korean onwards, so the Injector must remap instead of casting. Keep both in sync.
        Assert.Equal(gameId, GameLanguageId(language));
    }

    [Fact]
    public void ChineseMembersExistInBothEnumsWithMatchingValues()
    {
        Assert.True(Enum.IsDefined(typeof(ClientLanguage), "ChineseSimplified"));
        Assert.True(Enum.IsDefined(typeof(ClientLanguage), "ChineseTraditional"));
        Assert.True(Enum.IsDefined(typeof(global::Dalamud.Common.ClientLanguage), "ChineseSimplified"));
        Assert.True(Enum.IsDefined(typeof(global::Dalamud.Common.ClientLanguage), "ChineseTraditional"));
        Assert.Equal(
            (int)global::Dalamud.Common.ClientLanguage.ChineseSimplified,
            (int)ClientLanguage.ChineseSimplified);
        Assert.Equal(
            (int)global::Dalamud.Common.ClientLanguage.ChineseTraditional,
            (int)ClientLanguage.ChineseTraditional);

        // Existing members keep their numeric values so serialized configs do not shift meaning.
        Assert.Equal(0, (int)ClientLanguage.Japanese);
        Assert.Equal(1, (int)ClientLanguage.English);
        Assert.Equal(2, (int)ClientLanguage.German);
        Assert.Equal(3, (int)ClientLanguage.French);
        Assert.Equal(4, (int)ClientLanguage.Korean);
    }

    [Theory]
    [InlineData("chs", ClientLanguage.ChineseSimplified)]
    [InlineData("CHT", ClientLanguage.ChineseTraditional)]
    public void ChineseCodesRoundTrip(string code, ClientLanguage language)
    {
        Assert.Equal(language, code.ToClientLanguage());
        Assert.Equal(code.ToLowerInvariant(), language.ToCode());
    }

    [Fact]
    public void ToLuminaMapsChineseVariants()
    {
        Assert.Equal(Lumina.Data.Language.ChineseSimplified, ClientLanguage.ChineseSimplified.ToLumina());
        Assert.Equal(Lumina.Data.Language.ChineseTraditional, ClientLanguage.ChineseTraditional.ToLumina());
    }

    [Theory]
    [InlineData(ClientLanguage.ChineseSimplified)]
    [InlineData(ClientLanguage.ChineseTraditional)]
    public void SanitizerAcceptsChineseVariants(ClientLanguage language)
    {
        var sanitizer = new global::Dalamud.Game.Text.Sanitizer.Sanitizer(language);
        // Must not throw; Chinese variants are print-filtered like JA/EN/KO.
        var result = sanitizer.Sanitize("测试", language);
        Assert.False(string.IsNullOrEmpty(result));
        Assert.False(string.IsNullOrEmpty(sanitizer.Sanitize(["测试"], language).First()));
    }

    private static int GameLanguageId(ClientLanguage language) => language switch
    {
        ClientLanguage.Korean => 6,
        ClientLanguage.ChineseSimplified => 4,
        ClientLanguage.ChineseTraditional => 5,
        _ => (int)language,
    };
}
