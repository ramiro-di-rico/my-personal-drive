using Avalonia;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using MyPersonalDrive.Views.Shell;
using Xunit;

namespace MyPersonalDrive.UiTests;

/// <summary>
/// The sidebar's New menu hangs off an accent button, so its icons used to pick up the accent's
/// foreground stroke: near-black on the menu's dark surface, and close to invisible.
/// </summary>
public class MenuIconThemeTests : UiTestBase
{
    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void NewMenuIcons_UseTheIconToken_NotTheAccentForeground(string variantName)
    {
        var variant = variantName == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        var previous = Application.Current!.RequestedThemeVariant;
        Application.Current.RequestedThemeVariant = variant;
        try
        {
            var (window, _) = ShowReady();
            var sidebar = window.GetVisualDescendants().OfType<Sidebar>().Single();
            var newButton = sidebar.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("primary") && button.Flyout is MenuFlyout);

            newButton.Flyout!.ShowAt(newButton);
            Pump(window);

            Assert.True(window.TryFindResource("TextSecondaryBrush", variant, out var token) && token is ISolidColorBrush);
            Assert.True(window.TryFindResource("AccentForegroundBrush", variant, out var accent) && accent is ISolidColorBrush);
            var expected = ((ISolidColorBrush)token!).Color;
            var accentForeground = ((ISolidColorBrush)accent!).Color;

            var icons = ((MenuFlyout)newButton.Flyout).Items.OfType<MenuItem>().Select(item => item.Icon).OfType<Path>().ToList();
            Assert.Equal(3, icons.Count); // New folder, New text file, Upload files
            foreach (var icon in icons)
            {
                var stroke = Assert.IsAssignableFrom<ISolidColorBrush>(icon.Stroke).Color;
                Assert.Equal(expected, stroke);
                Assert.NotEqual(accentForeground, stroke);
            }

            newButton.Flyout.Hide();

            // The button's own icons stay on the accent foreground: they sit on the accent fill.
            var buttonIcon = newButton.GetVisualDescendants().OfType<Path>().First(path => path.Classes.Contains("icon"));
            Assert.Equal(accentForeground, Assert.IsAssignableFrom<ISolidColorBrush>(buttonIcon.Stroke).Color);
        }
        finally
        {
            Application.Current.RequestedThemeVariant = previous;
        }
    }
}
