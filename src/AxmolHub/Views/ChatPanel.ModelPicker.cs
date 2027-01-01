using System.Globalization;
using Avalonia.Markup.Xaml.MarkupExtensions;
using static AxmolHub.ChatWorkspace;

namespace AxmolHub;

public partial class ChatPanel
{
    private void InitializeModelPicker()
    {
        ModelSettingsPopup.Closed += (_, _) =>
        {
            SetInlineModelPickerOpen(false);
            ResetPopupBalanceState();
        };
        ModelPickerPanel.ModelSelected += choice => SelectModelAndClosePicker(choice.Provider.Id, choice.ModelName);
        ModelPickerPanel.EscapePressed += () => SetInlineModelPickerOpen(false);
    }

    private void UpdateProviderPoolSettingsSection(ChatModelOption? selected)
    {
        var poolEnabled = _chat.ActiveProviderPoolEnabled;
        var poolResolution = _chat.ResolveProviderPoolForModel(selected);

        _updatingReasoningControls = true;
        try
        {
            ProviderPoolSwitch.IsEnabled = true;
            ProviderPoolSwitch.IsChecked = poolEnabled;
        }
        finally
        {
            _updatingReasoningControls = false;
        }

        ProviderPoolTitleIcon.Bind(Avalonia.Controls.Shapes.Path.StrokeProperty,
            new DynamicResourceExtension(poolEnabled
                ? (poolResolution.TotalCount >= 2 && poolResolution.AvailableCount > 0 ? "Hub.Link" : "Hub.WarningText")
                : "Hub.TextTertiary"));

        ProviderPoolHintLabel.Text = !poolEnabled
            ? HubStrings.Get("ModelSettingsProviderPoolHintOff")
                : poolResolution.TotalCount == 0
                    ? HubStrings.Get("ModelSettingsProviderPoolHintNone")
                    : poolResolution.TotalCount == 1
                        ? HubStrings.Get("ModelSettingsProviderPoolHintSingle")
                        : poolResolution.AvailableCount == 0
                            ? string.Format(CultureInfo.CurrentCulture,
                                HubStrings.Get("ModelSettingsProviderPoolHintCooldown"), poolResolution.TotalCount)
                            : string.Format(CultureInfo.CurrentCulture,
                                HubStrings.Get("ModelSettingsProviderPoolHintReady"), poolResolution.AvailableCount, poolResolution.TotalCount);

        if (selected is null)
        {
            ModelSettingsProviderPill.IsVisible = false;
            ModelSettingsProviderPill.Classes.Set("active", false);
            ModelSettingsSelectedSeparator.IsVisible = false;
            ModelSettingsSelectedProvider.Text = "";
            ModelSettingsSelectedModel.Text = HubStrings.Get("NoAvailableChatModels");
        }
        else
        {
            var poolActiveBadge = poolEnabled && poolResolution.TotalCount >= 2;
            ModelSettingsProviderPill.IsVisible = true;
            ModelSettingsProviderPill.Classes.Set("active", poolActiveBadge);
            ModelSettingsSelectedSeparator.IsVisible = true;
            ModelSettingsSelectedProvider.Text = poolActiveBadge
                ? string.Format(CultureInfo.CurrentCulture,
                    HubStrings.Get("ModelPickerPoolButtonLabel"), poolResolution.AvailableCount, poolResolution.TotalCount)
                : selected.Provider.Name;
            ModelSettingsSelectedModel.Text = selected.DisplayName;
        }
    }

    private void ToggleInlineModelPicker()
        => SetInlineModelPickerOpen(!ModelPickerPanel.IsVisible);

    private void SetInlineModelPickerOpen(bool open)
    {
        if (open)
        {
            ModelPickerPanel.SearchText = "";
            ModelPickerPanel.IsVisible = true;
            RebuildModelPickerList(scrollSelectedIntoView: true);
            OpenModelMenuChevron.Classes.Set("expanded", true);
            ModelPickerPanel.FocusSearch();
        }
        else
        {
            ModelPickerPanel.IsVisible = false;
            OpenModelMenuChevron.Classes.Set("expanded", false);
        }
    }

    private void SelectModelAndClosePicker(string providerId, string modelName)
    {
        SetInlineModelPickerOpen(false);
        ModelSettingsPopup.IsOpen = false;
        _chat.SelectChatModel(providerId, modelName);
        RefreshModelPicker();
    }

    private void RebuildModelPickerList(bool scrollSelectedIntoView = true)
        => ModelPickerPanel.Refresh(_chat, _chat.SelectedChatModel, _chat.ActiveProviderPoolEnabled, scrollSelectedIntoView);
}
