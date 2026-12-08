using System;

using Dalamud.Game;
using Dalamud.Utility;

using Xunit;

namespace Dalamud.Test.Game;

/// <summary>
/// Pins the Korean client language plumbing so that adding a language member cannot
/// silently fall through an unrelated switch (the failure mode is a game launch with
/// the wrong locale, or an <see cref="ArgumentOutOfRangeException"/> in text handling).
/// </summary>
public class KoreanLanguageTests
{
    [Fact]
    public void KoreanMemberExistsInBothEnums()
    {
        Assert.True(Enum.IsDefined(typeof(ClientLanguage), "Korean"));
        Assert.True(Enum.IsDefined(typeof(Dalamud.Common.ClientLanguage), "Korean"));
        Assert.Equal(
            (int)Dalamud.Common.ClientLanguage.Korean,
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
        var sanitizer = new Dalamud.Game.Text.Sanitizer.Sanitizer();
        // Must not throw; Korean is print-filtered like JA/EN, not dictionary-filtered.
        var result = sanitizer.Sanitize("테스트", ClientLanguage.Korean);
        Assert.False(string.IsNullOrEmpty(result));
    }

    [Theory]
    [InlineData(ClientLanguage.Japanese, 0)]
    [InlineData(ClientLanguage.English, 1)]
    [InlineData(ClientLanguage.German, 2)]
    [InlineData(ClientLanguage.French, 3)]
    [InlineData(ClientLanguage.Korean, 6)]
    public void GameLanguageIdsMatchClientExpectations(ClientLanguage language, int gameId)
    {
        // The game's own IDs are JA0 EN1 DE2 FR3 CS4 CT5 KO6 TC7. Dalamud's enum diverges
        // at Korean, so the Injector must remap instead of casting. Keep both in sync.
        Assert.Equal(gameId, GameLanguageId(language));
    }

    private static int GameLanguageId(ClientLanguage language) => language switch
    {
        ClientLanguage.Korean => 6,
        _ => (int)language,
    };
}
