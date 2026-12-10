using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Extensions.Common;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Playnite.SDK;
using Playnite.SDK.Data;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

namespace GameManagement;

[UsedImplicitly]
public class GameManagementPlugin : GenericPlugin
{
    private readonly IPlayniteAPI _playniteAPI;
    private readonly ILogger<GameManagementPlugin> _logger;
    private ResourceDictionary? _localizationResources;

    public override Guid Id => Guid.Parse("a37e0963-91ac-4432-be2a-69e366c44726");

    public GameManagementPlugin(IPlayniteAPI playniteAPI) : base(playniteAPI)
    {
        _playniteAPI = playniteAPI;
        _logger = CustomLogger.GetLogger<GameManagementPlugin>(nameof(GameManagementPlugin));
        LoadLocalizationResources();
    }

    #region Localization

    private void LoadLocalizationResources()
    {
        try
        {
            string pluginDirectory = Path.GetDirectoryName(GetType().Assembly.Location)!;
            var localizationFolder = Path.Combine(pluginDirectory, "Localization");

            var culture = _playniteAPI.ApplicationSettings.Language ?? "en_US";
            var resourceFile = Path.Combine(localizationFolder, $"{culture}.xaml");

            if (!File.Exists(resourceFile))
            {
                resourceFile = Path.Combine(localizationFolder, "en_US.xaml");
                if (!File.Exists(resourceFile))
                {
                    _logger.LogWarning("Localization file not found, using default English strings.");
                    return;
                }
            }

            _localizationResources = new ResourceDictionary
            {
                Source = new Uri(resourceFile, UriKind.Absolute)
            };

            if (!Application.Current.Resources.MergedDictionaries.Contains(_localizationResources))
            {
                Application.Current.Resources.MergedDictionaries.Add(_localizationResources);
            }

            _logger.LogInformation("Loaded localization from {ResourceFile}", resourceFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load localization resources");
        }
    }

    private string GetLocalizedString(string key, string defaultValue)
    {
        if (_localizationResources != null && _localizationResources.Contains(key))
        {
            return _localizationResources[key] as string ?? defaultValue;
        }
        return defaultValue;
    }

    #endregion

    #region Menu Items

    public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
    {
        var allPlayniteGames = args.Games?.All(g => g.PluginId == Guid.Empty && g.IsInstalled) ?? false;

        if (allPlayniteGames)
        {
            var uninstallText = GetLocalizedString("GameManagement_Uninstall", "Uninstall");

            yield return new GameMenuItem
            {
                Action = UninstallGameMenuAction,
                Description = uninstallText
            };
        }
    }

    private void UninstallGameMenuAction(GameMenuItemActionArgs args)
    {
        UninstallGames(args);
    }

    #endregion

    #region Uninstall Logic

    private static readonly Guid InstallationStatusUpdaterId = Guid.Parse("ed9c467f-5ab5-478f-a09f-936146188ad0");

    private class UninstallPlan
    {
        public Game Game = null!;
        public UninstallTargetType TargetType;
        public string TargetPath = "";
        public List<int> ActionsToDisable = new();
        public bool MarkUninstalled;
    }

    private enum UninstallTargetType
    {
        InstallDirectory,
        ActionFolder,
        Rom
    }

    private void UninstallGames(GameMenuItemActionArgs args)
    {
        var games = args.Games;
        if (games is null || !games.Any()) return;

        // Estado da lista ANTES de qualquer alteração
        var selectedId = _playniteAPI.MainView.SelectedGames?.FirstOrDefault()?.Id;
        var visibleGames = (_playniteAPI.MainView.FilteredGames ?? new List<Game>())
            .OrderBy(g => string.IsNullOrEmpty(g.SortingName) ? g.Name : g.SortingName, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => g.Id)
            .ToList();

        var message = games.Count == 1
            ? GetLocalizedString("GameManagement_ConfirmationMessage", "Do you really want to uninstall this game?")
            : string.Format(GetLocalizedString("GameManagement_ConfirmationMessages",
                "Do you really want to uninstall these {0} games?"), games.Count);

        if (_playniteAPI.Dialogs.ShowMessage(message,
                GetLocalizedString("GameManagement_ConfirmationTitle", "Confirmation"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        // FASE 1: recolher decisões
        var plans = new List<UninstallPlan>();
        foreach (var game in games)
        {
            try
            {
                var plan = BuildUninstallPlan(game);
                if (plan != null) plans.Add(plan);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to build uninstall plan for {Name}", game.Name);
            }
        }

        if (plans.Count == 0) return;

        var leaving = new HashSet<Guid>(plans.Where(p => p.MarkUninstalled).Select(p => p.Game.Id));
        Guid? nextId = selectedId.HasValue && leaving.Contains(selectedId.Value)
            ? FindNextGame(selectedId.Value, visibleGames, leaving)
            : null;

        // FASE 2: apagar e gravar jogo a jogo, para a lista atualizar logo
        var failed = new List<string>();
        var anyUninstalled = false;

        _playniteAPI.Dialogs.ActivateGlobalProgress(progress =>
        {
            progress.ProgressMaxValue = plans.Count;

            foreach (var plan in plans)
            {
                if (progress.CancelToken.IsCancellationRequested) return;

                progress.Text = string.Format(
                    GetLocalizedString("GameManagement_ProgressText", "Uninstalling {0}"), plan.Game.Name);

                try
                {
                    DeleteTarget(plan);
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        // seleciona o vizinho antes de o jogo sair da lista
                        if (plan.MarkUninstalled && nextId.HasValue) _playniteAPI.MainView.SelectGame(nextId.Value);
                        SaveGame(plan);
                    });
                    anyUninstalled |= plan.MarkUninstalled;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to uninstall {Name}", plan.Game.Name);
                    failed.Add($"{plan.Game.Name}: {ex.Message}");
                }

                progress.CurrentProgressValue += 1;
            }
        }, new GlobalProgressOptions(
            string.Format(GetLocalizedString("GameManagement_ProgressTitle", "Uninstalling {0} games"), plans.Count),
            true));

        if (failed.Count > 0)
        {
            _playniteAPI.Dialogs.ShowErrorMessage(
                GetLocalizedString("GameManagement_Failed", "Some items could not be deleted:") +
                "\n\n" + string.Join("\n", failed),
                GetLocalizedString("GameManagement_ConfirmationTitle", "Confirmation"));
        }

        if (!anyUninstalled) return;

        TriggerInstallationStatusUpdater();

        // volta a selecionar depois de o Playnite terminar de atualizar a lista
        if (nextId.HasValue)
        {
            Application.Current.Dispatcher.BeginInvoke(
                new Action(() => _playniteAPI.MainView.SelectGame(nextId.Value)),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    private static Guid? FindNextGame(Guid current, List<Guid> visible, HashSet<Guid> leaving)
    {
        var index = visible.IndexOf(current);
        if (index < 0) return null;

        var candidates = visible.Skip(index + 1).Concat(visible.Take(index).Reverse());
        foreach (var id in candidates)
        {
            if (!leaving.Contains(id)) return id;
        }
        return null;
    }

    private UninstallPlan? BuildUninstallPlan(Game game)
    {
        var installDir = ResolveInstallDir(game);

        // ficheiro de cada ação do tipo "File", pelo índice da ação
        var actionFiles = new Dictionary<int, string>();
        for (var i = 0; i < (game.GameActions?.Count ?? 0); i++)
        {
            var file = ResolveActionFile(game, game.GameActions![i], installDir);
            if (file != null) actionFiles[i] = file;
        }

        var options = new Dictionary<string, UninstallPlan>();

        if (installDir != null && Directory.Exists(installDir) && Path.GetPathRoot(installDir)!.TrimEnd('\\') != installDir)
        {
            var label = string.Format(GetLocalizedString("GameManagement_DeleteFull",
                "[UNINSTALL GAME] Delete entire installation directory: {0}"), installDir);
            options[label] = new UninstallPlan
            {
                Game = game,
                TargetType = UninstallTargetType.InstallDirectory,
                TargetPath = installDir,
                MarkUninstalled = true
            };
        }

        // opções por ação: só quando há mais de uma, ou quando não há pasta de instalação
        if (actionFiles.Count > 1 || installDir == null)
        {
            var folders = actionFiles.Values
                .Select(f => Path.GetDirectoryName(f)!)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var folder in folders)
            {
                if (!IsSafeActionFolder(folder, installDir)) continue;

                // todas as ações cujo ficheiro vai desaparecer com esta pasta
                var affected = actionFiles.Where(a => IsSameOrInside(a.Value, folder)).Select(a => a.Key).ToList();
                var names = string.Join(", ", affected.Select(i => game.GameActions![i].Name ?? "(unnamed)"));
                var label = string.Format(GetLocalizedString("GameManagement_DeleteAction",
                    "[DELETE ACTION] {0} -> folder: {1}"), names, folder);

                var othersRemain = actionFiles.Keys.Except(affected).Any() || (game.Roms?.Any() ?? false);
                options[label] = new UninstallPlan
                {
                    Game = game,
                    TargetType = UninstallTargetType.ActionFolder,
                    TargetPath = folder,
                    ActionsToDisable = affected,
                    // sem pasta principal e sem mais nada: o jogo deixa de estar instalado
                    MarkUninstalled = installDir == null && !othersRemain
                };
            }
        }

        if (options.Count == 0) return BuildRomPlan(game);

        if (options.Count == 1)
        {
            var only = options.First();
            var confirm = _playniteAPI.Dialogs.ShowMessage(
                string.Format(GetLocalizedString("GameManagement_ConfirmSingleTarget",
                    "Delete the following target for '{0}'?\n\n{1}"), game.Name, only.Key),
                GetLocalizedString("GameManagement_ConfirmationTitle", "Confirmation"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            return confirm == MessageBoxResult.Yes ? only.Value : null;
        }

        var selected = ShowSelectionDialog(
            GetLocalizedString("GameManagement_SelectTargetTitle", "Select what to delete"),
            string.Format(GetLocalizedString("GameManagement_SelectTarget",
                "Choose which element of '{0}' to delete:"), game.Name),
            options.Keys.ToList());

        return selected != null && options.TryGetValue(selected, out var plan) ? plan : null;
    }

    private string? ResolveInstallDir(Game game)
    {
        if (string.IsNullOrWhiteSpace(game.InstallDirectory)) return null;

        try
        {
            var expanded = _playniteAPI.ExpandGameVariables(game, game.InstallDirectory);
            return Path.IsPathRooted(expanded) ? Path.GetFullPath(expanded).TrimEnd('\\', '/') : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve install dir for {Name}", game.Name);
            return null;
        }
    }

    private string? ResolveActionFile(Game game, GameAction action, string? installDir)
    {
        if (action.Type != GameActionType.File || string.IsNullOrWhiteSpace(action.Path)) return null;

        try
        {
            var path = _playniteAPI.ExpandGameVariables(game, action.Path).Trim('"');
            if (!Path.IsPathRooted(path))
            {
                if (installDir == null) return null;
                path = Path.Combine(installDir, path);
            }

            var full = Path.GetFullPath(path);
            return File.Exists(full) ? full : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve action path {Path} for {Game}", action.Path, game.Name);
            return null;
        }
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        var parent = folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return (path.TrimEnd('\\', '/') + Path.DirectorySeparatorChar).StartsWith(parent, StringComparison.OrdinalIgnoreCase);
    }

    // impede apagar a pasta principal (ou uma acima dela), a raiz de um disco ou pastas do sistema
    private bool IsSafeActionFolder(string folder, string? installDir)
    {
        if (string.Equals(folder.TrimEnd('\\'), Path.GetPathRoot(folder)!.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return false;

        if (installDir != null && IsSameOrInside(installDir, folder)) return false;

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(windows) && IsSameOrInside(folder, windows)) return false;

        var protectedFolders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            _playniteAPI.Paths.ApplicationPath
        };

        return !protectedFolders.Any(p => !string.IsNullOrEmpty(p) && IsSameOrInside(p, folder));
    }

    private UninstallPlan? BuildRomPlan(Game game)
    {
        var romPath = game.Roms?.FirstOrDefault()?.Path;
        if (string.IsNullOrWhiteSpace(romPath)) return null;

        try
        {
            var full = Path.GetFullPath(_playniteAPI.ExpandGameVariables(game, romPath));
            if (!File.Exists(full)) return null;

            return new UninstallPlan
            {
                Game = game,
                TargetType = UninstallTargetType.Rom,
                TargetPath = full,
                MarkUninstalled = true
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve ROM for {Name}", game.Name);
            return null;
        }
    }

    private void DeleteTarget(UninstallPlan plan)
    {
        if (plan.TargetType == UninstallTargetType.Rom)
        {
            File.Delete(plan.TargetPath);
        }
        else
        {
            DeleteDirectory(new DirectoryInfo(plan.TargetPath));
        }
        _logger.LogInformation("Deleted {Path} for {Name}", plan.TargetPath, plan.Game.Name);
    }

    // remove também ficheiros "só de leitura" e não entra em atalhos/junções
    private static void DeleteDirectory(DirectoryInfo directory)
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var file in directory.GetFiles())
            {
                file.Attributes = FileAttributes.Normal;
                file.Delete();
            }
            foreach (var child in directory.GetDirectories()) DeleteDirectory(child);
            directory.Attributes = FileAttributes.Directory;
        }
        directory.Delete();
    }

    private void SaveGame(UninstallPlan plan)
    {
        // gravar uma cópia permite ao Playnite detetar o que mudou e refiltrar a lista
        var game = Serialization.GetClone(_playniteAPI.Database.Games.Get(plan.Game.Id));

        if (plan.MarkUninstalled) game.IsInstalled = false;

        // o Playnite não tem "ação desativada": deixa de ser ação de jogo e fica marcada no nome
        var tag = GetLocalizedString("GameManagement_DisabledTag", "[DISABLED]");
        foreach (var index in plan.ActionsToDisable)
        {
            var action = game.GameActions[index];
            action.IsPlayAction = false;
            if (action.Name?.StartsWith(tag) != true) action.Name = $"{tag} {action.Name}".Trim();
        }

        _playniteAPI.Database.Games.Update(game);
    }

    private string? ShowSelectionDialog(string title, string message, List<string> options)
    {
        var app = Application.Current;
        if (app?.Dispatcher == null) return null;

        string? result = null;

        app.Dispatcher.Invoke(() =>
        {
            var window = new Window
            {
                Title = title,
                Width = 620,
                Height = 420,
                WindowStartupLocation = app.MainWindow != null
                    ? WindowStartupLocation.CenterOwner
                    : WindowStartupLocation.CenterScreen,
                Owner = app.MainWindow,
                ResizeMode = ResizeMode.CanResize,
                ShowInTaskbar = false
            };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var textBlock = new TextBlock
            {
                Text = message,
                Margin = new Thickness(10),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(textBlock, 0);
            grid.Children.Add(textBlock);

            var listBox = new ListBox { Margin = new Thickness(10) };
            foreach (var opt in options) listBox.Items.Add(opt);
            listBox.SelectedIndex = -1;
            Grid.SetRow(listBox, 1);
            grid.Children.Add(listBox);

            var buttonPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(10)
            };

            var okButton = new Button
            {
                Content = "OK",
                Width = 90,
                Margin = new Thickness(5),
                IsDefault = true
            };
            var cancelButton = new Button
            {
                Content = "Cancel",
                Width = 90,
                Margin = new Thickness(5),
                IsCancel = true
            };
            buttonPanel.Children.Add(okButton);
            buttonPanel.Children.Add(cancelButton);
            Grid.SetRow(buttonPanel, 2);
            grid.Children.Add(buttonPanel);

            window.Content = grid;

            okButton.Click += (s, e) =>
            {
                result = listBox.SelectedItem as string;
                window.Close();
            };
            cancelButton.Click += (s, e) => window.Close();

            window.ShowDialog();
        });

        return result;
    }

    // executa o item de menu "verificar estado de instalação" do Installation Status Updater
    private void TriggerInstallationStatusUpdater()
    {
        try
        {
            var isu = _playniteAPI.Addons.Plugins.FirstOrDefault(p => p.Id == InstallationStatusUpdaterId);
            if (isu == null) return;

            var description = ResourceProvider.GetString("LOCInstallation_Status_Updater_MenuItemStatusUpdaterDescription");
            var item = isu.GetMainMenuItems(new GetMainMenuItemsArgs())
                .FirstOrDefault(i => i.Description == description);

            if (item == null)
            {
                _logger.LogWarning("Installation Status Updater menu item not found");
                return;
            }

            item.Action(new MainMenuItemActionArgs());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to trigger Installation Status Updater");
        }
    }

    #endregion
}
