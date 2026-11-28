using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private DropDownButton FontPicker(string selected, Action<string> apply)
    {
        var name = new TextBlock { Text = selected, TextTrimming = TextTrimming.CharacterEllipsis };
        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Left };
        var button = new DropDownButton { Content = name, Flyout = flyout, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(button, L("FontFamily"));
        flyout.Opening += (_, _) =>
        {
            if (flyout.Content != null) return;
            var fonts = CanvasTextFormat.GetSystemFontFamilies().Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
            var filter = new TextBox { PlaceholderText = L("SearchFonts") };
            AutomationProperties.SetName(filter, L("SearchFonts"));
            var list = new ListView { Height = 330, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
                ItemsSource = fonts };
            list.ItemTemplate = (DataTemplate)XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <Grid ColumnSpacing="12">
                        <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                        <TextBlock Text="{Binding}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
                        <TextBlock Grid.Column="1" Text="Aa 123" FontFamily="{Binding}" FontSize="18" VerticalAlignment="Center"/>
                    </Grid>
                </DataTemplate>
                """);
            filter.TextChanged += (_, _) => list.ItemsSource = string.IsNullOrWhiteSpace(filter.Text) ? fonts :
                fonts.Where(font => font.Contains(filter.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToArray();
            list.ItemClick += (_, e) =>
            {
                if (e.ClickedItem is not string family) return;
                name.Text = family;
                flyout.Hide();
                apply(family);
            };
            flyout.Content = new StackPanel { Width = 245, Spacing = 8, Children = { filter, list } };
        };
        return button;
    }
}
