using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitDriveConnector.Addin.Services;
using RevitDriveConnector.Core.IPC;
using RevitDriveConnector.Core.Localization;
using RevitDriveConnector.Core.Models;
using RevitDriveConnector.Core.Utils;

namespace RevitDriveConnector.Addin.UI
{
    public partial class OpenProjectWindow : Window
    {
        private readonly UIApplication _uiapp;
        private readonly NamedPipeIpcClient _ipcClient = new();
        private bool _isGoogleConnected = false;
        private bool _promptedSignIn = false;
        public ObservableCollection<CloudProjectItem> Projects { get; } = new();
        public CloudProjectItem? SelectedProject { get; private set; }

        public OpenProjectWindow(UIApplication uiapp)
        {
            InitializeComponent();
            IconHelper.ApplyWindowIcon(this);
            _uiapp = uiapp;
            LvProjects.ItemsSource = Projects;

            ApplyLocalization();

            Loaded += async (s, e) =>
            {
                await RefreshAccountStatusAsync();
                await LoadProjectsAsync();
            };
        }

        private void ApplyLocalization()
        {
            Title = Loc.Tr("Open_Title");
            TxtHeaderTitle.Text = Loc.Tr("Open_Header");
            TxtHeaderSubtitle.Text = Loc.Tr("Open_Subtitle");
            TxtAccountBadge.Text = Loc.Tr("Open_NoAccount");
            BtnManageAccount.Content = Loc.Tr("Open_Manage");

            ColName.Header = Loc.Tr("Open_ColName");
            ColSource.Header = Loc.Tr("Open_ColSource");
            ColStatus.Header = Loc.Tr("Open_ColStatus");
            ColVersion.Header = Loc.Tr("Open_ColVersion");
            ColModified.Header = Loc.Tr("Open_ColModified");

            BtnRefresh.Content = Loc.Tr("Open_Refresh");
            BtnShare.Content = Loc.Tr("Open_Collaborators");
            BtnCancel.Content = Loc.Tr("Open_Cancel");
            BtnOpen.Content = Loc.Tr("Open_OpenLocal");
            ChkCreateNewLocal.Content = Loc.Tr("Open_ChkCreateNewLocal");
        }

        private async Task RefreshAccountStatusAsync()
        {
            _isGoogleConnected = false;
            try
            {
                var resp = await _ipcClient.SendRequestAsync(new IpcRequest
                {
                    Command = IpcCommand.GetGoogleAccountStatus
                }, timeoutMs: 10000);

                if (resp.Success && !string.IsNullOrEmpty(resp.DataJson))
                {
                    var acct = JsonSerializer.Deserialize<GoogleAccountInfo>(resp.DataJson);
                    if (acct != null && acct.IsConnected)
                    {
                        _isGoogleConnected = true;
                        TxtAccountBadge.Text = acct.Email;
                        TxtAccountBadge.Foreground = System.Windows.Media.Brushes.ForestGreen;
                        return;
                    }
                }
            }
            catch
            {
            }

            TxtAccountBadge.Text = Loc.Tr("Open_NoAccount");
            TxtAccountBadge.Foreground = System.Windows.Media.Brushes.Crimson;
        }

        private async void BtnManageAccount_Click(object sender, RoutedEventArgs e)
        {
            var win = new GoogleAccountWindow();
            win.ShowDialog();
            await RefreshAccountStatusAsync();
            await LoadProjectsAsync();
        }

        private async Task LoadProjectsAsync()
        {
            TxtStatus.Text = Loc.Tr("Open_Searching");
            TxtStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(2, 132, 199));
            Projects.Clear();
            BtnOpen.IsEnabled = false;

            try
            {
                var resp = await _ipcClient.SendRequestAsync(new IpcRequest
                {
                    Command = IpcCommand.ListCloudProjects
                }, timeoutMs: 30000);

                // Ricontrolla lo stato account nel caso ListCloudProjects abbia rilevato e pulito un token scaduto
                await RefreshAccountStatusAsync();

                if (!resp.Success || string.IsNullOrEmpty(resp.DataJson))
                {
                    TxtStatus.Text = $"{Loc.Tr("Common_Error")}: {resp.ErrorMessage ?? "No response from daemon"}";
                    TxtStatus.Foreground = System.Windows.Media.Brushes.Crimson;
                    return;
                }

                var list = JsonSerializer.Deserialize<List<CloudProjectItem>>(resp.DataJson);
                if (list != null && list.Count > 0)
                {
                    foreach (var item in list)
                    {
                        Projects.Add(item);
                    }

                    if (_isGoogleConnected)
                    {
                        TxtStatus.Text = Loc.Format("Open_FoundCount", list.Count);
                    }
                    else
                    {
                        TxtStatus.Text = Loc.Format("Open_FoundLocalOnly", list.Count);
                        TxtStatus.Foreground = System.Windows.Media.Brushes.DarkOrange;
                    }
                }
                else if (!_isGoogleConnected)
                {
                    TxtStatus.Text = Loc.Tr("Open_ConnectRequired");
                    TxtStatus.Foreground = System.Windows.Media.Brushes.Crimson;

                    if (!_promptedSignIn)
                    {
                        _promptedSignIn = true;
                        var ask = MessageBox.Show(
                            Loc.Tr("Open_ConnectPrompt"),
                            Loc.Tr("Open_Title"),
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Information);

                        if (ask == MessageBoxResult.Yes)
                        {
                            var win = new GoogleAccountWindow();
                            win.ShowDialog();
                            await RefreshAccountStatusAsync();
                            if (_isGoogleConnected)
                            {
                                await LoadProjectsAsync();
                            }
                        }
                    }
                }
                else
                {
                    TxtStatus.Text = Loc.Tr("Open_NoProjects");
                }
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"{Loc.Tr("Common_Error")}: {ex.Message}";
                TxtStatus.Foreground = System.Windows.Media.Brushes.Crimson;
            }
        }

        private void LvProjects_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            SelectedProject = LvProjects.SelectedItem as CloudProjectItem;
            BtnOpen.IsEnabled = SelectedProject != null;
            BtnShare.IsEnabled = SelectedProject != null;
            if (SelectedProject != null)
            {
                BtnOpen.Content = SelectedProject.IsMountedLocally ? Loc.Tr("Open_OpenLocal") : Loc.Tr("Open_SyncAndOpen");
            }
        }

        private void BtnShare_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedProject == null) return;
            var shareWin = new ShareProjectWindow(SelectedProject.Name);
            shareWin.ShowDialog();
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await RefreshAccountStatusAsync();
            await LoadProjectsAsync();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private async void BtnOpen_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedProject == null) return;

            BtnOpen.IsEnabled = false;
            TxtStatus.Text = Loc.Format("Open_Aligning", SelectedProject.Name);

            try
            {
                void ReportProgress(TransferProgressInfo info)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (info.TotalBytes > 0)
                        {
                            double mbDone = info.BytesTransferred / (1024.0 * 1024.0);
                            double mbTotal = info.TotalBytes / (1024.0 * 1024.0);
                            double speed = info.BytesPerSecond / (1024.0 * 1024.0);
                            TxtStatus.Text = $"{info.Phase}: {info.Percentage:F0}% ({mbDone:F1}/{mbTotal:F1} MB • {speed:F1} MB/s) — {info.CurrentFileName}";
                        }
                        else if (!string.IsNullOrWhiteSpace(info.CurrentFileName))
                        {
                            TxtStatus.Text = $"{info.Phase} — {info.CurrentFileName}";
                        }
                    }));
                }

                IpcResponse resp;
                if (!SelectedProject.IsMountedLocally)
                {
                    TxtStatus.Text = Loc.Format("Open_SyncingCloud", SelectedProject.Name);
                    var mountReq = new
                    {
                        ProjectName = SelectedProject.Name,
                        CloudFolderId = SelectedProject.CloudFolderId
                    };

                    resp = await Task.Run(() => _ipcClient.SendRequestAsync(new IpcRequest
                    {
                        Command = IpcCommand.MountCloudProject,
                        PayloadJson = JsonSerializer.Serialize(mountReq)
                    }, timeoutMs: 1800000, progressCallback: ReportProgress));
                }
                else
                {
                    string candidateProjectDir = !string.IsNullOrWhiteSpace(SelectedProject.LocalCachePath)
                        ? SelectedProject.LocalCachePath
                        : Path.Combine(AppConfig.Load().LocalCachePath, SelectedProject.Name);
                    var pendingUpload = CentralSnapshotHelper.ReadPendingUpload(candidateProjectDir);
                    if (pendingUpload != null)
                    {
                        var askPending = MessageBox.Show(
                            $"È stata rilevata una sincronizzazione locale precedente di '{pendingUpload.User}' (basata su v{pendingUpload.ExpectedBaseVersion}) non ancora caricata su Google Drive.\n\n" +
                            "Scaricando la versione aggiornata da Google Drive, lo stato pendente locale verrà scartato (consigliato poi aprire con 'Crea nuovo locale').\n\n" +
                            "Vuoi scartare lo stato pendente e riallineare il progetto da Google Drive?",
                            "Drive Connector - Upload Pendente Rilevato",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning);

                        if (askPending != MessageBoxResult.Yes)
                        {
                            TxtStatus.Text = Loc.Tr("Common_Cancel");
                            BtnOpen.IsEnabled = true;
                            return;
                        }
                    }

                    var prepReq = new
                    {
                        ProjectId = SelectedProject.Id,
                        ProjectName = SelectedProject.Name,
                        CloudFolderId = SelectedProject.CloudFolderId,
                        User = _uiapp.Application.Username
                    };

                    resp = await Task.Run(() => _ipcClient.SendRequestAsync(new IpcRequest
                    {
                        Command = IpcCommand.DownloadAndPrepareProject,
                        PayloadJson = JsonSerializer.Serialize(prepReq)
                    }, timeoutMs: 1800000, progressCallback: ReportProgress));

                    if (resp.Success && pendingUpload != null)
                    {
                        CentralSnapshotHelper.ClearPendingUpload(candidateProjectDir);
                    }
                }

                if (!resp.Success || string.IsNullOrEmpty(resp.DataJson))
                {
                    TxtStatus.Text = $"{Loc.Tr("Common_Error")}: {resp.ErrorMessage}";
                    BtnOpen.IsEnabled = true;
                    return;
                }

                var prepResult = JsonSerializer.Deserialize<Dictionary<string, string>>(resp.DataJson);
                string centralPath = prepResult?["CentralPath"] ?? "";

                if (!File.Exists(centralPath))
                {
                    TxtStatus.Text = Loc.Tr("Open_CentralNotFound");
                    BtnOpen.IsEnabled = true;
                    return;
                }

                string projectDir = Path.GetDirectoryName(Path.GetDirectoryName(centralPath)!)!;
                string localDir = Path.Combine(projectDir, "Local");
                Directory.CreateDirectory(localDir);

                string username = _uiapp.Application.Username;
                var openDocPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Autodesk.Revit.DB.Document openDoc in _uiapp.Application.Documents)
                {
                    if (!string.IsNullOrWhiteSpace(openDoc.PathName))
                    {
                        try { openDocPaths.Add(Path.GetFullPath(openDoc.PathName)); } catch { }
                    }
                }

                string localFilePath = WorksharingCompatibilityService.ResolveActiveLocalFilePath(localDir, SelectedProject.Name, username, openDocPaths);

                var centralModelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(centralPath);
                var localModelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(localFilePath);

                // 1. Se il file locale è già aperto in Revit, verifica la compatibilità o ricarica in sicurezza
                foreach (Autodesk.Revit.DB.Document openDoc in _uiapp.Application.Documents)
                {
                    if (string.Equals(openDoc.PathName, localFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        var openCompat = WorksharingCompatibilityService.InspectLocalCompatibility(localFilePath, centralPath, projectDir);
                        if (!openCompat.IsCompatible)
                        {
                            MessageBox.Show(
                                $"La copia locale attualmente aperta è incompatibile con il centrale aggiornato ({openCompat.Reason}).\n\n" +
                                "Salva eventuali modifiche con 'File → Salva con nome', chiudi il file e riaprilo con 'Crea nuovo locale' spuntato.",
                                Loc.Tr("Ribbon_TabName"),
                                MessageBoxButton.OK,
                                MessageBoxImage.Warning);
                            BtnOpen.IsEnabled = true;
                            return;
                        }

                        Autodesk.Revit.UI.TaskDialog.Show(Loc.Tr("Ribbon_TabName"), Loc.Tr("Open_LocalAlreadyOpen"));
                        try
                        {
                            SynchronizationCoordinator.SuppressNextReloadAlignment = true;
                            openDoc.ReloadLatest(new Autodesk.Revit.DB.ReloadLatestOptions());
                            WorksharingCompatibilityService.WriteLocalLineageSidecar(localFilePath, centralPath, projectDir);
                            SynchronizationCoordinator.RefreshOpenDocumentLineage(openDoc, centralPath);
                        }
                        catch { }
                        finally
                        {
                            SynchronizationCoordinator.SuppressNextReloadAlignment = false;
                        }
                        DialogResult = true;
                        Close();
                        return;
                    }
                }

                // 2. Verifica che il modello centrale abbia il worksharing attivo (senza mai ri-salvare come centrale un modello già workshared,
                //    altrimenti si altera la corrispondenza degli episodi delle copie locali dei collaboratori)
                try
                {
                    var centralInfo = BasicFileInfo.Extract(centralPath);
                    if (!centralInfo.IsWorkshared)
                    {
                        TxtStatus.Text = Loc.Tr("Gatekeeper_Subtitle");
                        var lockIpcResp = await _ipcClient.SendRequestAsync(new IpcRequest
                        {
                            Command = IpcCommand.AcquireSyncLock,
                            PayloadJson = JsonSerializer.Serialize(new LockRequest
                            {
                                ProjectId = SelectedProject.Name,
                                User = username,
                                Machine = Environment.MachineName,
                                TimeoutSeconds = 180
                            })
                        }, timeoutMs: 25000);

                        var lockResp = lockIpcResp.Success && !string.IsNullOrEmpty(lockIpcResp.DataJson)
                            ? JsonSerializer.Deserialize<LockResponse>(lockIpcResp.DataJson)
                            : null;

                        if (lockResp == null || lockResp.Status != SyncLockStatus.LockAcquired || string.IsNullOrEmpty(lockResp.LockToken))
                        {
                            TxtStatus.Text = lockResp?.Message ?? lockIpcResp.ErrorMessage ?? "Progetto occupato da un collega durante l'inizializzazione.";
                            BtnOpen.IsEnabled = true;
                            return;
                        }

                        string lockToken = lockResp.LockToken;
                        bool lockReleasedByUpload = false;
                        try
                        {
                            var verifyResp = await _ipcClient.SendRequestAsync(new IpcRequest
                            {
                                Command = IpcCommand.VerifySyncIntegrity,
                                PayloadJson = JsonSerializer.Serialize(new
                                {
                                    ProjectId = SelectedProject.Name,
                                    User = username
                                })
                            }, timeoutMs: 180000);

                            var integrity = verifyResp.Success && !string.IsNullOrEmpty(verifyResp.DataJson)
                                ? JsonSerializer.Deserialize<SyncIntegrityResult>(verifyResp.DataJson)
                                : null;

                            if (integrity == null || !integrity.IsAligned)
                            {
                                TxtStatus.Text = integrity?.Message ?? verifyResp.ErrorMessage ?? "Impossibile allineare il progetto da Google Drive.";
                                BtnOpen.IsEnabled = true;
                                return;
                            }

                            centralInfo = BasicFileInfo.Extract(centralPath);
                            if (!centralInfo.IsWorkshared)
                            {
                                var openOpts = new OpenOptions();
                                Document tempDoc;
                                SynchronizationCoordinator.AllowInternalCentralAccess = true;
                                try
                                {
                                    tempDoc = _uiapp.Application.OpenDocumentFile(centralModelPath, openOpts);
                                    if (!tempDoc.IsWorkshared)
                                    {
                                        tempDoc.EnableWorksharing("Shared Levels and Grids", "Workset1");
                                    }
                                    var saveOpts = new SaveAsOptions { OverwriteExistingFile = true };
                                    var wsOpts = new WorksharingSaveAsOptions { SaveAsCentral = true };
                                    saveOpts.SetWorksharingOptions(wsOpts);
                                    tempDoc.SaveAs(centralPath, saveOpts);
                                    try
                                    {
                                        var relOpts = new RelinquishOptions(true)
                                        {
                                            StandardWorksets = true,
                                            ViewWorksets = true,
                                            FamilyWorksets = true,
                                            UserWorksets = true,
                                            CheckedOutElements = true
                                        };
                                        WorksharingUtils.RelinquishOwnership(tempDoc, relOpts, new TransactWithCentralOptions());
                                    }
                                    catch { }
                                    tempDoc.Close(false);
                                }
                                finally
                                {
                                    SynchronizationCoordinator.AllowInternalCentralAccess = false;
                                }

                                var uploadResp = await _ipcClient.SendRequestAsync(new IpcRequest
                                {
                                    Command = IpcCommand.UploadProjectChanges,
                                    PayloadJson = JsonSerializer.Serialize(new
                                    {
                                        ProjectId = SelectedProject.Name,
                                        CentralPath = centralPath,
                                        LockToken = lockToken,
                                        User = username,
                                        ExpectedBaseVersion = integrity.CloudVersion,
                                        ExpectedBaseHash = integrity.ExpectedHash,
                                        IsNewCentralEpoch = true
                                    })
                                }, timeoutMs: 180000);
                                lockReleasedByUpload = true;

                                if (!uploadResp.Success)
                                {
                                    TxtStatus.Text = uploadResp.ErrorMessage ?? "Errore durante il caricamento del modello centrale abilitato al Worksharing.";
                                    BtnOpen.IsEnabled = true;
                                    return;
                                }
                            }
                        }
                        finally
                        {
                            if (!lockReleasedByUpload)
                            {
                                try
                                {
                                    await _ipcClient.SendRequestAsync(new IpcRequest
                                    {
                                        Command = IpcCommand.ReleaseSyncLock,
                                        PayloadJson = JsonSerializer.Serialize(new
                                        {
                                            ProjectId = SelectedProject.Name,
                                            LockToken = lockToken,
                                            User = username
                                        })
                                    }, timeoutMs: 10000);
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[OpenProjectWindow] Central check warning: {ex.Message}");
                }

                bool shouldCreateNew = ChkCreateNewLocal.IsChecked == true || !File.Exists(localFilePath);

                if (!shouldCreateNew)
                {
                    var compat = WorksharingCompatibilityService.InspectLocalCompatibility(localFilePath, centralPath, projectDir);
                    if (!compat.IsCompatible)
                    {
                        AppLogger.Info("OpenProjectWindow", $"Copia locale incompatibile sostituita automaticamente ({compat.Reason}).");
                        shouldCreateNew = true;
                    }
                }

                if (shouldCreateNew)
                {
                    localFilePath = WorksharingCompatibilityService.CreateOrReplaceCompatibleLocal(
                        centralPath,
                        localDir,
                        SelectedProject.Name,
                        username,
                        projectDir,
                        openDocPaths,
                        out string? rescuedDesktopCopyPath);
                    localModelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(localFilePath);

                    if (!string.IsNullOrEmpty(rescuedDesktopCopyPath))
                    {
                        MessageBox.Show(
                            "La precedente copia locale risultava non allineata al modello centrale ed aveva modifiche locali non sincronizzate.\n\n" +
                            $"Per non farti perdere nulla, è stata salvata una copia di sicurezza sul Desktop:\n{rescuedDesktopCopyPath}\n\n" +
                            "Ora verrà aperta la nuova copia locale allineata e compatibile.",
                            Loc.Tr("Ribbon_TabName"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }
                }

                var finalOpenOpts = new OpenOptions
                {
                    DetachFromCentralOption = DetachFromCentralOption.DoNotDetach
                };

                SynchronizationCoordinator.ActiveProjectId = SelectedProject.Name;
                SynchronizationCoordinator.SuppressNextAutoReload = true;
                DialogResult = true;
                Close();

                RecentFilesService.RegisterInRevitRecentFiles(_uiapp.Application.VersionNumber, localFilePath);
                SynchronizationCoordinator.SuppressNextOpenIntercept = true;
                try
                {
                    _uiapp.OpenAndActivateDocument(localModelPath, finalOpenOpts, false);
                }
                finally
                {
                    SynchronizationCoordinator.SuppressNextOpenIntercept = false;
                }

                if (!shouldCreateNew)
                {
                    try
                    {
                        var openedDoc = _uiapp.ActiveUIDocument?.Document;
                        if (openedDoc != null && openedDoc.IsWorkshared)
                        {
                            SynchronizationCoordinator.SuppressNextReloadAlignment = true;
                            openedDoc.ReloadLatest(new Autodesk.Revit.DB.ReloadLatestOptions());
                            WorksharingCompatibilityService.WriteLocalLineageSidecar(localFilePath, centralPath, projectDir);
                            SynchronizationCoordinator.RefreshOpenDocumentLineage(openedDoc, centralPath);
                        }
                    }
                    catch (Exception reloadEx)
                    {
                        MessageBox.Show(
                            $"{Loc.Tr("Open_LocalIncompatibleNotice")}\n\nDettaglio: {reloadEx.Message}",
                            Loc.Tr("Ribbon_TabName"),
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                    finally
                    {
                        SynchronizationCoordinator.SuppressNextReloadAlignment = false;
                    }
                }
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"{Loc.Tr("Common_Error")}: {ex.Message}";
                BtnOpen.IsEnabled = true;
            }
        }

        private static void SafeDeleteFileAndDirectory(string filePath, string dirPath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.SetAttributes(filePath, FileAttributes.Normal);
                    File.Delete(filePath);
                }
            }
            catch { }

            try
            {
                if (Directory.Exists(dirPath))
                {
                    var di = new DirectoryInfo(dirPath);
                    foreach (var fi in di.GetFiles("*", SearchOption.AllDirectories))
                    {
                        try { fi.Attributes = FileAttributes.Normal; } catch { }
                    }
                    di.Delete(true);
                }
            }
            catch { }
        }
    }
}
