/*
ImageGlass - A Fast, Seamless Photo Viewer
Copyright (C) 2010 - 2027 DUONG DIEU PHAP
Project homepage: https://imageglass.org

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using ImageGlass.Common.Localization;
using ImageGlass.Common.ServiceProviders;
using ImageGlass.Common.ServiceProviders.Update;
using ImageGlass.Common.Types;
using ImageGlass.UI;
using ImageGlass.UI.Windowing;
using ImageGlass.Windows;
using System;
using System.IO;
using System.Linq;

namespace ImageGlass.Common.Windows;

public partial class GeneralSettingsView : SettingsPageView
{
    public GeneralSettingsView()
    {
        InitializeComponent();
    }


    /// <summary>
    /// Creates the page bound to the given working-copy view model.
    /// </summary>
    public GeneralSettingsView(SettingsViewModel vm, SettingsNavId navId, LangId? pageLabel = null) : this()
    {
        Initialize(vm, navId, pageLabel);
    }


    protected override void Build()
    {
        var startupDir = BHelper.BasePath;

        // real physical path (MSIX-aware) so the links open where the files actually live
        var configDir = BHelper.GetRealPlatformConfigDir();
        var userConfig = BHelper.GetRealPlatformConfigDir(Config.CONFIG_USER);

        // Locations
        BindLink(PART_StartupDir, LangId.Settings_StartupDir, startupDir,
            () => BHelper.OpenFolderPath(startupDir));
        BindLink(PART_ConfigDir, LangId.Settings_ConfigDir, configDir,
            () => BHelper.OpenFolderPath(configDir));
        BindLink(PART_UserConfig, LangId.Settings_UserConfigFile, userConfig,
            () => OpenUserConfigFile(userConfig));

        // Actions
        BindLink(PART_GetHelp, LangId._GetHelp, OpenHelpDocs);
        BindLink(PART_ResetSettings, LangId.Settings_ResetSettings, ShowQuickSetup);

        // Folders
        BuildFolderSetting(PART_DefaultDirectory, PART_BrowseDefaultDirectory,
            ConfigId.DefaultDirectory, LangId.Settings_DefaultDirectory);
        BuildFolderSetting(PART_OutputDirectory, PART_BrowseOutputDirectory,
            ConfigId.OutputDirectory, LangId.Settings_OutputDirectory);

        // Startup
        BindToggle(PART_WelcomeImage, ConfigId.EnableWelcomeImage,
            LangId.Settings_EnableWelcomeImage, LangId.Settings_Startup);
        BindToggle(PART_LastSeenImage, ConfigId.EnableLastSeenImage,
            LangId.Settings_EnableLastSeenImage, LangId.Settings_Startup);
        BindToggle(PART_MultiInstances, ConfigId.EnableMultiInstances,
            LangId.Settings_EnableMultiInstances, LangId.Settings_Startup);

        // App update — AutoUpdate is stored as a date string; "0" means disabled.
        BindAutoUpdateToggle(PART_AutoUpdate, ConfigId.AutoUpdate,
            LangId.Settings_AutoUpdate, LangId.Settings_AppUpdate);
        BindLink(PART_SeeWhatIsSent, LangId.Settings_SeeWhatIsSent, ShowUsageStatsPreview);

        BindToggle(PART_AutoInstallUpdate, ConfigId.EnableAutoInstallUpdate,
            LangId.Settings_EnableAutoInstallUpdate, LangId.Settings_AppUpdate);
        ProGate(ConfigId.EnableAutoInstallUpdate, PART_AutoInstallUpdateBadge, PART_AutoInstallUpdate);

        // nothing to offer on a channel that cannot install its own updates, or when an admin locked it
        var canSelfUpdate = Core.UpdateProvider.CanInstallUpdate;
        PART_AutoInstallUpdateRow.IsVisible = canSelfUpdate;
        SetLocalizedText(PART_CheckForUpdate, LangId._CheckForUpdate);
        PART_CheckForUpdate.Click += (_, _) => CheckForUpdate();
        PART_CheckForUpdate.IsVisible = !FeatureManager.IsLocked(API.IG_CheckForUpdate);
        RegisterSearchKey(PART_CheckForUpdate, LangId._CheckForUpdate, null, LangId.Settings_AppUpdate);

        // Others
        BindIntInput(PART_MsgDuration, ConfigId.InAppMessageDuration,
            LangId.Settings_InAppMessageDuration, LangId.Settings_Others);
    }


    /// <summary>
    /// Binds a folder box and its browse button.
    /// </summary>
    private void BuildFolderSetting(PhTextBox box, PhButton browseButton, ConfigId id, LangId label)
    {
        SetLocalizedText(browseButton, LangId._Browse);

        box.Text = VM.GetValue(id, string.Empty);
        box.TextChanged += (_, _) => StageFolder(box, id);
        box.LostFocus += (_, _) => ValidateFolder(box);
        browseButton.Click += (_, _) => BrowseFolderAsync(box, id);

        RegisterSearchKey(box, label, id, LangId.Settings_Folders);
        DisableIfLocked(id, box, browseButton);
    }


    /// <summary>
    /// Stages the typed folder; an unusable value keeps the previously staged one and is
    /// reported when the box loses focus, so typing never saves a folder that cannot be opened.
    /// </summary>
    private void StageFolder(PhTextBox box, ConfigId id)
    {
        var text = box.Text?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            VM.SetValue(id, string.Empty);
            return;
        }

        if (TryNormalizeFolder(text, out var dir)) VM.SetValue(id, dir);
    }


    /// <summary>
    /// Reports the typed folder when it cannot be used.
    /// </summary>
    private void ValidateFolder(PhTextBox box)
    {
        var text = box.Text?.Trim() ?? string.Empty;
        if (text.Length == 0 || TryNormalizeFolder(text, out _)) return;

        DataValidationErrors.SetError(box,
            new ValidationException(Core.Lang[LangId._Validation_FolderPath]));
    }


    /// <summary>
    /// Resolves a typed folder to its full path, failing when it is not an existing absolute folder.
    /// </summary>
    private static bool TryNormalizeFolder(string text, out string dir)
    {
        dir = string.Empty;

        try
        {
            if (!Path.IsPathFullyQualified(text)) return false;
            dir = Path.GetFullPath(text);
        }
        catch
        {
            return false;
        }

        return Directory.Exists(dir);
    }


    /// <summary>
    /// Picks the folder from the system folder dialog.
    /// </summary>
    private async void BrowseFolderAsync(PhTextBox box, ConfigId id)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null) return;

            var current = VM.GetValue(id, string.Empty);
            var startFolder = string.IsNullOrEmpty(current)
                ? null
                : await topLevel.StorageProvider.TryGetFolderFromPathAsync(current);

            var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                AllowMultiple = false,
                SuggestedStartLocation = startFolder,
            });

            var dir = folders?.ElementAtOrDefault(0)?.TryGetLocalPath();
            if (string.IsNullOrEmpty(dir)) return;

            box.Text = dir;
            VM.SetValue(id, dir);
        }
        catch
        {
            // an async void handler must never reach the unhandled-error dialog
        }
    }


    /// <summary>
    /// Binds a checkbox to the string-based <c>AutoUpdate</c> config (date string vs. "0").
    /// </summary>
    private void BindAutoUpdateToggle(CheckBox chk, ConfigId id, LangId label, LangId? section)
    {
        var current = VM.GetValue(id, "0");
        chk.IsChecked = !string.Equals(current, "0", StringComparison.OrdinalIgnoreCase);
        chk.IsCheckedChanged += (_, _) =>
            VM.SetValue(id, (chk.IsChecked ?? false) ? BHelper.FormatUtcRoundtrip(DateTime.UtcNow) : "0");

        RegisterSearchKey(chk, label, id, section);
    }


    /// <summary>
    /// Runs a manual update check: opens the update window in its checking state.
    /// </summary>
    private static async void CheckForUpdate()
    {
        try
        {
            _ = await Core.API.RunApiAsync(API.IG_CheckForUpdate, "true");
        }
        catch {}
    }


    /// <summary>
    /// Shows the exact User-Agent this install would send on a scheduled update check.
    /// </summary>
    private async void ShowUsageStatsPreview()
    {
        try
        {
            var owner = TopLevel.GetTopLevel(this) as PhWindow;

            _ = await ModalWindow.ShowInfoAsync(owner, new ModalWindowOptions
            {
                Title = Core.Lang[LangId.Settings_SeeWhatIsSent],
                Details = UsageStatsAgent.Build(withStats: true),
            });
        }
        catch
        {
            // an async void handler must never reach the unhandled-error dialog
        }
    }


    /// <summary>
    /// Opens the online documentation.
    /// </summary>
    private async void OpenHelpDocs()
    {
        try
        {
            await BHelper.OpenUrlAsync(this, "https://imageglass.org/docs", $"from_setting_{NavId}");
        }
        catch
        {
            // an async void handler must never reach the unhandled-error dialog
        }
    }


    /// <summary>
    /// Opens the Quick Setup wizard, which owns the reset-to-defaults flow.
    /// </summary>
    private async void ShowQuickSetup()
    {
        try
        {
            var quickSetup = new QuickSetupWindow();
            _ = await quickSetup.ShowAsync(TopLevel.GetTopLevel(this) as PhWindow);
        }
        catch
        {
            // an async void handler must never reach the unhandled-error dialog
        }
    }


    /// <summary>
    /// Opens the user config file in the system's default editor.
    /// Falls back to revealing it in the file explorer when no editor is associated.
    /// </summary>
    private static async void OpenUserConfigFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            // open the file's own (already-resolved) folder, not the unresolved config dir
            BHelper.OpenFolderPath(Path.GetDirectoryName(filePath));
            return;
        }

        try
        {
            // open the JSON file in the app associated with its file type (shell-execute)
            var exitCode = await BHelper.RunExeAsync(filePath);
            if (exitCode == 0) return;
        }
        catch { }

        // no associated editor -> reveal in explorer instead
        BHelper.OpenFilePath(filePath);
    }

}
