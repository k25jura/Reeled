using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private static string[]? cachedSystemFonts;
    private static DataTemplate? fontPickerItemTemplate;

    private DropDownButton FontPicker(string selected, Action<string> apply)
    {
        var button = EditorDropDown(selected);
        var name = (TextBlock)button.Content;
        name.MaxLines = 2;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var flyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Left };
        button.Flyout = flyout;
        AutomationProperties.SetName(button, L("FontFamily"));
        flyout.Opening += (_, _) =>
        {
            if (flyout.Content != null) return;
            var fonts = cachedSystemFonts ??= CanvasTextFormat.GetSystemFontFamilies().Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
            var filter = new TextBox { PlaceholderText = L("SearchFonts") };
            AutomationProperties.SetName(filter, L("SearchFonts"));
            fontPickerItemTemplate ??= (DataTemplate)XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <Grid ColumnSpacing="12">
                        <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                        <TextBlock Text="{Binding}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
                        <TextBlock Grid.Column="1" Text="Aa 123" FontFamily="{Binding}" FontSize="18" VerticalAlignment="Center"/>
                    </Grid>
                </DataTemplate>
                """);
            var list = new ListView { Height = 330, IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
                ItemsSource = fonts, ItemTemplate = fontPickerItemTemplate };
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
