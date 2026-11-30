using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The app's Inter font must resolve in every weight the UI uses. App.axaml gives every window the
/// <c>fonts:Inter#Inter</c> family; that key only exists once <see cref="Program.ConfigureFonts"/>
/// has registered the Inter collection. Forgetting it used to abort the real app on its first window
/// ("Could not create glyphTypeface ... Weight: SemiBold") while every test still passed, because the
/// tests configured fonts themselves. <see cref="TestAppBuilder"/> now calls the same method and
/// renders with a real font manager, so dropping the registration fails here.
/// </summary>
public class FontRegistrationTests
{
    [AvaloniaTheory]
    [InlineData(400)]
    [InlineData(500)]
    [InlineData(600)]
    [InlineData(700)]
    public void Window_font_family_resolves_to_Inter_at_every_weight(int weight)
    {
        var window = new Window();
        try
        {
            window.Show();
            var family = window.FontFamily;
            Assert.Contains("Inter", family.Name);

            var typeface = new Typeface(family, FontStyle.Normal, (FontWeight)weight);
            var resolved = FontManager.Current.TryGetGlyphTypeface(typeface, out var glyphTypeface);

            Assert.True(resolved, $"No glyph typeface for {family.Name} at weight {weight}.");
            Assert.NotNull(glyphTypeface);
            Assert.StartsWith("Inter", glyphTypeface.FamilyName);
        }
        finally
        {
            window.Close();
        }
    }
}
