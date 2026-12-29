using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Reeled.Helpers;
using Reeled.Models;
using Reeled.Services;
using Reeled.Services.Agents;
using Reeled.Services.Sharing;
using Reeled.ViewModels;

namespace Reeled.Views;

/// <summary>Settings, AI agents: what an agent may do in Reeled, and how to connect one.</summary>
public sealed partial class SettingsPage
{
    private bool _syncingAgents;

    private AgentPreferences AgentPrefs => Storage.CurrentSettings.Agents ??= new AgentPreferences();

    private void LocalizeAgents(ILocalizationService loc)
    {
        if (AgentsSectionTitle == null) return;
        AgentsSectionTitle.Text = loc["Cat_Agents"];
        AgentsEnabledTitleText.Text = loc["Agents_EnabledTitle"];
        AgentsEnabledSubtitleText.Text = loc["Agents_EnabledSubtitle"];
        AgentsReadLabel.Text = loc["Agents_AllowRead"];
        AgentsReadHint.Text = loc["Agents_AllowReadHint"];
        AgentsOrganizeLabel.Text = loc["Agents_AllowOrganize"];
        AgentsOrganizeHint.Text = loc["Agents_AllowOrganizeHint"];
        AgentsCreateLabel.Text = loc["Agents_AllowCreate"];
        AgentsCreateHint.Text = loc["Agents_AllowCreateHint"];
        AgentsShareLabel.Text = loc["Agents_AllowShareAndDelete"];
        AgentsShareHint.Text = loc["Agents_AllowShareAndDeleteHint"];
        AgentsAskShareLabel.Text = loc["Agents_AskShare"];
        AgentsAskDeleteLabel.Text = loc["Agents_AskDelete"];
        AgentsAskDeleteHint.Text = string.Format(loc["Agents_AskDeleteHint"], AgentCatalog.MaxUnaskedDeletes);
        AgentsConnectTitleText.Text = loc["Agents_ConnectTitle"];
        AgentsConnectSubtitleText.Text = loc["Agents_ConnectSubtitle"];
        AgentsCopyPromptButton.Content = loc["Agents_CopyPrompt"];
        AgentsDetailsTitleText.Text = loc["Agents_DetailsTitle"];
        AgentsDetailsSubtitleText.Text = loc["Agents_DetailsSubtitle"];
        AgentsDetailsButton.Content = loc["Agents_ViewDetails"];
        SyncAgents(animate: false);
    }

    private void SyncAgents(bool animate)
    {
        var prefs = AgentPrefs;
        _syncingAgents = true;
        AgentsEnabledToggle.IsOn = prefs.Enabled;
        AgentsReadToggle.IsOn = prefs.Read;
        AgentsOrganizeToggle.IsOn = prefs.Organize;
        AgentsCreateToggle.IsOn = prefs.Create;
        AgentsShareToggle.IsOn = prefs.ShareAndDelete;
        AgentsAskShareToggle.IsOn = prefs.AskBeforeSharing;
        AgentsAskDeleteToggle.IsOn = prefs.AskBeforeDeleting;
        _syncingAgents = false;
        AgentsCopyPromptButton.IsEnabled = prefs.Enabled;
        SetConditionalReveal(AgentsAskHost, prefs.ShareAndDelete, animate);
        SetConditionalReveal(AgentsPermissionsHost, prefs.Enabled, animate);
    }

    private void OnAgentsToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingAgents || _isInitializing || AgentsAskDeleteToggle == null) return;
        var prefs = AgentPrefs;
        prefs.Enabled = AgentsEnabledToggle.IsOn;
        prefs.Read = AgentsReadToggle.IsOn;
        prefs.Organize = AgentsOrganizeToggle.IsOn;
        prefs.Create = AgentsCreateToggle.IsOn;
        prefs.ShareAndDelete = AgentsShareToggle.IsOn;
        prefs.AskBeforeSharing = AgentsAskShareToggle.IsOn;
        prefs.AskBeforeDeleting = AgentsAskDeleteToggle.IsOn;
        _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
        AgentServer.Apply();
        SyncAgents(animate: true);
    }

    private static string AgentCommand => Environment.ProcessPath ?? "Reeled.exe";

    private static readonly JsonSerializerOptions AgentJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string AgentConfig => JsonSerializer.Serialize(new
    {
        mcpServers = new { reeled = new { command = AgentCommand, args = new[] { AgentBridge.Argument } } }
    }, AgentJson);

    /// <summary>Written for the agent, so it stays English in every language.</summary>
    private static string AgentPrompt => $"""
        Connect yourself to Reeled, the app with my game clips, through its MCP server on this PC. It is a local stdio server named "reeled".

        Command: {AgentCommand}
        Argument: {AgentBridge.Argument}

        In Claude Code, run:
        claude mcp add --scope user reeled -- "{AgentCommand}" {AgentBridge.Argument}

        In other apps, add this to their MCP settings and keep the servers that are already there:
        {AgentConfig}

        If you can't change your own settings, tell me exactly what to paste where. A restart of your app or a new chat may be needed. Reeled has to be open. To check the connection, call list_library and tell me how many clips I have.
        """;

    private void OnAgentsCopyPromptClick(object sender, RoutedEventArgs e)
    {
        bool copied = ShareService.CopyText(AgentPrompt);
        ViewModel.MarkStatus(copied ? SettingsViewModel.StatusGlyphs.Copied : SettingsViewModel.StatusGlyphs.Error, error: !copied);
        ShowStatusToast(ViewModel.Loc[copied ? "Agents_PromptCopied" : "Agents_CopyFailed"]);
    }

    private async void OnAgentsDetailsClick(object sender, RoutedEventArgs e)
    {
        try { await ShowAgentDetailsAsync(); }
        catch (Exception ex) { Log.Error("AgentDetails", ex); }
    }

    private async Task ShowAgentDetailsAsync()
    {
        var loc = ViewModel.Loc;
        var theme = ActualTheme != ElementTheme.Default ? ActualTheme : App.CurrentTheme;
        var log = await AgentLog.ReadAsync(50);

        TextBlock Line(string text, double size, string brush, bool strong = false) => new()
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = !strong,
            FontWeight = strong ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = ThemeBrushes.Get(brush, theme)
        };
        TextBox Code(string name, string text)
        {
            var box = new TextBox
            {
                AcceptsReturn = true, Text = text, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, // in this order, or only the first line stays
                FontFamily = new FontFamily("Consolas"), FontSize = 12, MaxHeight = 220
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
            AutomationProperties.SetName(box, name);
            return box;
        }

        var panel = new StackPanel { Spacing = 8, Width = 478 };
        panel.Children.Add(Line(loc["Agents_DetailsServer"], 14, "TextFillColorPrimaryBrush", strong: true));
        panel.Children.Add(Line(loc["Agents_DetailsServerText"], 12.5, "TextFillColorSecondaryBrush"));
        panel.Children.Add(Code(loc["Agents_DetailsServer"], AgentConfig));

        var tools = Line(loc["Agents_DetailsTools"], 14, "TextFillColorPrimaryBrush", strong: true);
        tools.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(tools);
        foreach (var group in AgentCatalog.Tools.GroupBy(t => t.Permission))
        {
            string state = AgentPrefs.Allows(group.Key) ? string.Empty : $" ({loc["Agents_DetailsOff"]})";
            panel.Children.Add(Line(AgentServer.SwitchName(group.Key) + state, 12.5, "TextFillColorSecondaryBrush"));
            var names = Line(string.Join(", ", group.Select(t => t.Name)), 12, "TextFillColorTertiaryBrush");
            names.FontFamily = new FontFamily("Consolas");
            panel.Children.Add(names);
        }

        var activity = Line(loc["Agents_DetailsActivity"], 14, "TextFillColorPrimaryBrush", strong: true);
        activity.Margin = new Thickness(0, 8, 0, 0);
        panel.Children.Add(activity);
        panel.Children.Add(log.Count == 0
            ? Line(loc["Agents_DetailsNoActivity"], 12.5, "TextFillColorSecondaryBrush")
            : Code(loc["Agents_DetailsActivity"], string.Join(Environment.NewLine, log)));

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = theme,
            Title = loc["Agents_DetailsTitle"],
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 14, 0) },
            CloseButtonText = loc["Dialog_ClipInfo_Close"],
            DefaultButton = ContentDialogButton.Close
        };
        await dialog.ShowSafeAsync();
    }
}
