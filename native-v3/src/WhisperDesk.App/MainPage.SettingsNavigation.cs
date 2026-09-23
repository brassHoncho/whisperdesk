using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private void SettingsPanel_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateSettingsSearchPresentation();
    }

    private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_terminal || _loading || !_startupSucceeded)
            return;
        UpdateSettingsSearchPresentation();
    }

    private void UpdateSettingsSearchPresentation()
    {
        if (SettingsSearchBox is null || SettingsSearchResults is null || SettingsSearchStatusText is null)
            return;

        var query = SettingsSearchBox.Text;
        if (string.IsNullOrWhiteSpace(query))
        {
            SettingsSearchResults.ItemsSource = null;
            SettingsSearchResults.Visibility = Visibility.Collapsed;
            SettingsSearchStatusText.Text = string.Empty;
            SettingsSearchStatusText.Visibility = Visibility.Collapsed;
            return;
        }

        var results = NativeSettingsSearch.Search(query);
        SettingsSearchResults.ItemsSource = results;
        SettingsSearchResults.Visibility = Visibility.Visible;
        SettingsSearchStatusText.Text = results.Count switch
        {
            0 => "No matching setting sections.",
            1 => "1 setting section found.",
            _ => $"{results.Count} setting sections found.",
        };
        SettingsSearchStatusText.Visibility = Visibility.Visible;
    }

    private void SettingsSearchResults_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_terminal || _loading || !_startupSucceeded || SettingsNavigationBlocked || e.ClickedItem is not NativeSettingsSection section)
            return;

        switch (section.Id)
        {
            case NativeSettingsSectionId.Audio:
                NavigateSettingsTarget("dictate", DictatePanel, MicBox, MicBox); break;
            case NativeSettingsSectionId.VoiceDetection:
                NavigateSettingsTarget("dictate", DictatePanel, VoiceSettingsSection, VoiceDetectionBox); break;
            case NativeSettingsSectionId.Dictation:
                NavigateSettingsTarget("settings", SettingsPanel, DictationSettingsSection, HotkeyBox); break;
            case NativeSettingsSectionId.Output:
                NavigateSettingsTarget("output", SettingsPanel, OutputSettingsSection, DictationOutputModeBox); break;
            case NativeSettingsSectionId.Appearance:
                NavigateSettingsTarget("appearance", SettingsPanel, AppearanceSettingsSection, AppearanceThemeBox); break;
            case NativeSettingsSectionId.Advanced:
                NavigateSettingsTarget("advanced", SettingsPanel, AdvancedSettingsSection, RuntimeBox); break;
            case NativeSettingsSectionId.Models:
                NavigateSettingsTarget("models", ModelsPanel, ModelPageHeading, ModelsScrollViewer); break;
            case NativeSettingsSectionId.Vocabulary:
                NavigateSettingsTarget("vocabulary", VocabularyPanel, VocabularyProfileBox, VocabularyProfileBox); break;
            case NativeSettingsSectionId.Privacy:
                NavigateSettingsTarget("privacy", PrivacyPanel, PrivacyPageHeading, PrivacyScrollViewer); break;
        }
    }

    private void OpenDictationPreferences_Click(object sender, RoutedEventArgs e)
    {
        NavigateSettingsTarget("settings", SettingsPanel, DictationSettingsSection, HotkeyBox);
    }

    // Test content is revealed only by an explicit command. Selecting
    // Audio or observing a new recorder revision must not open a transcript view.
    private void RevealDictationTest(Control? focusTarget = null)
    {
        if (SettingsNavigationBlocked) return;
        SelectExistingNavigationItem("dictate");
        if (SelectedNavigationTag() != "dictate" || DictatePanel.Visibility != Visibility.Visible) return;
        FocusSettingsTarget(DictationTestSection, focusTarget);
    }

    private void RenderSettingsDestination(string? tag)
    {
        var title = tag switch { "settings" => "Shortcuts", "output" => "Output", "appearance" => "Appearance", "advanced" => "Advanced", _ => null };
        SettingsPanel.Visibility = title is not null ? Visibility.Visible : Visibility.Collapsed;
        DictationSettingsSection.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        OutputSettingsSection.Visibility = tag == "output" ? Visibility.Visible : Visibility.Collapsed;
        AppearanceSettingsSection.Visibility = tag == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        AdvancedDictationSection.Visibility = AdvancedSettingsSection.Visibility =
            tag == "advanced" ? Visibility.Visible : Visibility.Collapsed;
        if (title is null) return;
        SettingsPageTitle.Text = title;
        SettingsPanel.UpdateLayout();
        SettingsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void NavigateSettingsTarget(string tag, FrameworkElement panel, FrameworkElement target, Control? focus = null)
    {
        if (SettingsNavigationBlocked) return;
        SelectExistingNavigationItem(tag);
        if (SelectedNavigationTag() != tag || panel.Visibility != Visibility.Visible || target.Visibility != Visibility.Visible) return;
        FocusSettingsTarget(target, focus);
    }

    private void SelectExistingNavigationItem(string exactTag)
    {
        if (_terminal || _loading || !_startupSucceeded)
            return;
        foreach (var item in Nav.MenuItems.OfType<NavigationViewItem>())
        {
            if (item.Tag is string tag && string.Equals(tag, exactTag, StringComparison.Ordinal))
            {
                Nav.SelectedItem = item;
                return;
            }
        }
    }

    private static void FocusSettingsTarget(FrameworkElement target, Control? focusTarget = null)
    {
        if (target is Expander expander) expander.IsExpanded = true;
        target.UpdateLayout();
        target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        if (focusTarget is not ScrollViewer)
            focusTarget?.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        var control = focusTarget ?? target as Control;
        if (control is { IsEnabled: true, Visibility: Visibility.Visible }) control.Focus(FocusState.Programmatic);
    }
}
