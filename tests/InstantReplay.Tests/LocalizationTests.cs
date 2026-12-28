using System.Globalization;
using Aura.Core.Settings;
using Xunit;

namespace InstantReplay.Tests;

public class LocalizationTests
{
    [Theory]
    [InlineData("ru-RU", AppLanguage.System, AppLanguage.Ru)]
    [InlineData("ru-KZ", AppLanguage.System, AppLanguage.Ru)]
    [InlineData("en-GB", AppLanguage.System, AppLanguage.En)]
    [InlineData("fr-FR", AppLanguage.System, AppLanguage.En)]
    [InlineData("en-US", AppLanguage.Ru, AppLanguage.Ru)]
    [InlineData("ru-RU", AppLanguage.En, AppLanguage.En)]
    public void FollowsWindowsUnlessOverridden(string culture, AppLanguage choice, AppLanguage expected)
    {
        Assert.Equal(expected, Loc.Resolve(choice, CultureInfo.GetCultureInfo(culture)));
    }

    [Fact]
    public void MissingOrUnknownLanguageUsesSystemAndSavedChoiceIsRespected()
    {
        Assert.Equal(AppLanguage.System, new AppSettings().Language);
        Assert.Equal(AppLanguage.System, SettingsManager.Deserialize("{}").Language);
        Assert.Equal(AppLanguage.System, SettingsManager.Deserialize("""{"Language":"unknown"}""").Language);
        Assert.Equal(AppLanguage.Ru, SettingsManager.Deserialize("""{"Language":"Ru"}""").Language);
        Assert.Equal(AppLanguage.En, SettingsManager.Deserialize("""{"Language":"En"}""").Language);
    }
}
