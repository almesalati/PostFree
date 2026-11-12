using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Context menus as on a desktop (each popup a top level of its own): the menu is wide enough for every entry's header, keys and
/// submenu chevron, and a submenu opens beside its entry.
/// </summary>
[Collection(nameof(SmokeTests))] // flips the shared headless options while it runs
public sealed class MenuLayoutTests
{
    [Fact]
    public Task A_menu_fits_its_keys_and_chevrons_and_a_submenu_opens_beside_its_entry() => Sta.Run(async () =>
    {
        HeadlessOptions.Current.OverlayPopups = false;
        try
        {
            var target = new Border { Width = 300, Height = 200, Background = Avalonia.Media.Brushes.Transparent };
            var window = new Window { Width = 1000, Height = 700, Content = target };
            var submenu = new MenuItem { Header = "New", ItemsSource = new[] { new MenuItem { Header = "HTTP request" }, new MenuItem { Header = "Folder" } } };
            var keys = new MenuItem { Header = "Short", InputGesture = new KeyGesture(Key.Delete, KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt) };
            var menu = new ContextMenu
            {
                ItemsSource = new object[]
                {
                    new MenuItem { Header = "Open settings", InputGesture = new KeyGesture(Key.Enter) },
                    submenu,
                    new MenuItem { Header = "A rather long entry without keys" },
                    keys,
                },
            };
            window.Show();
            await Sta.Idle();
            window.MouseMove(new Point(40, 30));
            menu.Open(target);
            await Settle();

            var root = Assert.IsType<PopupRoot>(TopLevel.GetTopLevel(menu));
            var width = root.ClientSize.Width;
            foreach (var item in menu.ItemsSource.OfType<MenuItem>())
            {
                var header = item.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_HeaderPresenter");
                var gesture = item.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_InputGestureText");
                Assert.True(Right(header, root) <= Left(gesture, root), $"'{item.Header}': its keys overlap its header");
                Assert.True(Right(gesture, root) < width, $"'{item.Header}': its keys ({Right(gesture, root)}) end past the menu's edge ({width})");
            }
            var chevron = submenu.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "PART_ChevronPath");
            Assert.True(chevron.IsEffectivelyVisible);
            Assert.True(Right(chevron, root) < width, $"the submenu chevron ({Right(chevron, root)}) ends past the menu's edge ({width})");
            Assert.Equal("Ctrl+Shift+Alt+Del", keys.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_InputGestureText").Text);

            submenu.IsSubMenuOpen = true;
            await Settle();
            var subRoot = Assert.IsType<PopupRoot>(TopLevel.GetTopLevel(submenu.GetVisualDescendants().OfType<Popup>().Single().Child!));
            var menuRight = root.PointToScreen(new Point(width, 0)).X;
            var subLeft = subRoot.PointToScreen(default).X;
            Assert.InRange(subLeft, menuRight - 12, menuRight + 4); // beside the menu (Fluent overlaps it by a few pixels), not past it
            var entryTop = submenu.PointToScreen(default).Y;
            Assert.InRange(subRoot.PointToScreen(default).Y, entryTop - 8, entryTop + 8); // level with its entry
            menu.Close();
            window.Close();
        }
        finally
        {
            HeadlessOptions.Current.OverlayPopups = true;
        }
    });

    static double Left(Visual v, Visual root) => v.TranslatePoint(default, root)!.Value.X;

    static double Right(Visual v, Visual root) => v.TranslatePoint(new Point(v.Bounds.Width, 0), root)!.Value.X;

    static async Task Settle()
    {
        for (var i = 0; i < 4; i++)
        {
            await Sta.Idle(10);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }
}
