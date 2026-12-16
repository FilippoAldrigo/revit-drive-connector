using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitDriveConnector.Addin.Services;
using RevitDriveConnector.Core.IPC;
using RevitDriveConnector.Core.Models;
using RevitDriveConnector.Core.Utils;

namespace RevitDriveConnector.Addin.UI
{
    public class RevisionDisplayRow
    {
        public string RevisionId { get; set; } = string.Empty;
        public long Version { get; set; }
        public DateTime ModifiedTimeUtc { get; set; }
        public long SizeBytes { get; set; }
        public string AuthorName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
    }

    public partial class ProjectHistoryWindow : Window
    {
        private readonly UIApplication _uiapp;
        private readonly NamedPipeIpcClient _ipcClient = new();
        private readonly string _projectId;
        private readonly string _currentUser;

        public ProjectHistoryWindow(UIApplication uiapp, string projectId, string currentUser)
        {
            InitializeComponent();
            IconHelper.ApplyWindowIcon(this);
            _uiapp = uiapp;
            _projectId = projectId;
            _currentUser = currentUser;

            TxtTitle.Text = $"Cronologia Modello Centrale: '{projectId}'";
            Loaded += async (s, e) => await LoadHistoryAsync();
        }

        private async Task LoadHistoryAsync()
        {
            TxtSubtitle.Text = "Interrogazione revisioni Google Drive in corso...";
            BtnRollback.IsEnabled = false;

            try
            {
                var resp = await Task.Run(() => _ipcClient.SendRequestAsync(new IpcRequest
                {
                    Command = IpcCommand.GetVersionHistory,
                    PayloadJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["ProjectId"] = _projectId })
                }, timeoutMs: 20000));

                if (!resp.Success || string.IsNullOrEmpty(resp.DataJson))
                {
                    TxtSubtitle.Text = $"Impossibile recuperare la cronologia: {resp.ErrorMessage}";
                    return;
                }

                var history = JsonSerializer.Deserialize<ProjectHistoryResponse>(resp.DataJson);
                if (history == null || history.Revisions == null || history.Revisions.Count == 0)
                {
                    TxtSubtitle.Text = "Nessuna revisione storica trovata per questo progetto.";
                    LstRevisions.ItemsSource = null;
                    return;
                }

                var rows = new List<RevisionDisplayRow>();
                foreach (var r in history.Revisions)
                {
                    double mb = r.SizeBytes / (1024.0 * 1024.0);
                    rows.Add(new RevisionDisplayRow
                    {
                        RevisionId = r.RevisionId,
                        Version = r.Version,
                        ModifiedTimeUtc = r.ModifiedTimeUtc.ToLocalTime(),
                        SizeBytes = r.SizeBytes,
                        AuthorName = string.IsNullOrWhiteSpace(r.AuthorName) ? r.AuthorEmail : r.AuthorName,
                        Description = $"{r.Description} ({mb:F1} MB)"
                    });
                }

                LstRevisions.ItemsSource = rows;
                TxtSubtitle.Text = $"Versione centrale attiva: v{history.CurrentVersion} (disponibili {rows.Count} revisioni).";
            }
            catch (Exception ex)
            {
                TxtSubtitle.Text = $"Errore di connessione: {ex.Message}";
                AppLogger.Error("ProjectHistoryWindow", "Errore caricamento cronologia", ex);
            }
        }

        private void LstRevisions_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            BtnRollback.IsEnabled = LstRevisions.SelectedItem is RevisionDisplayRow;
        }

        private async void BtnRollback_Click(object sender, RoutedEventArgs e)
        {
            if (LstRevisions.SelectedItem is not RevisionDisplayRow selected) return;

            var confirm = MessageBox.Show(
                $"ATTENZIONE: Stai per ripristinare il modello centrale alla versione del {selected.ModifiedTimeUtc:yyyy-MM-dd HH:mm:ss} (Autore: {selected.AuthorName}).\n\n" +
                "Questa operazione ricostruirà in modo pulito il modello centrale e la nuova epoca worksharing su Google Drive, creando subito un nuovo file locale compatibile.\n" +
                "I colleghi dovranno riaprire il progetto da 'Apri da Google Drive' per ricevere la versione ripristinata.\n\n" +
                "Vuoi procedere con il Rollback?",
                "Conferma Rollback Modello Centrale",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;

            var rollbackPayload = JsonSerializer.Serialize(new RollbackRequest
            {
                ProjectId = _projectId,
                RevisionId = selected.RevisionId,
                User = _currentUser,
                Machine = Environment.MachineName,
                Reason = $"Rollback manuale a revisione {selected.Version} ({selected.ModifiedTimeUtc:yyyy-MM-dd HH:mm})"
            });

            var stageDlg = new SyncProgressDialog(
                $"Rollback Progetto '{_projectId}' (1/2)",
                "Acquisizione lock e scaricamento revisione storica...",
                new IpcRequest
                {
                    Command = IpcCommand.StageRollbackRevision,
                    PayloadJson = rollbackPayload
                },
                timeoutMs: 600000);

            stageDlg.ShowDialog();
            var stageResp = stageDlg.Response;
            if (stageResp == null || !stageResp.Success || string.IsNullOrEmpty(stageResp.DataJson))
            {
                MessageBox.Show(
                    $"Impossibile scaricare la revisione storica:\n{stageResp?.ErrorMessage ?? "Errore sconosciuto"}",
                    "Errore Rollback",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            var stage = JsonSerializer.Deserialize<StageRollbackResponse>(stageResp.DataJson);
            if (stage == null || !stage.Success || string.IsNullOrEmpty(stage.StagingRvtPath) || !File.Exists(stage.StagingRvtPath))
            {
                MessageBox.Show("File storico di staging non valido o mancante.", "Errore Rollback", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            bool lockReleasedByUpload = false;
            try
            {
                string centralPath = stage.CentralPath;
                string centralDir = Path.GetDirectoryName(centralPath)!;
                string projectDir = Path.GetDirectoryName(centralDir)!;
                string localDir = Path.Combine(projectDir, "Local");

                // 1. Collect currently open docs belonging to this project (we'll close them safely AFTER activating the new local)
                var openProjectDocs = new List<Document>();
                var openDocPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Document openDoc in _uiapp.Application.Documents)
                {
                    if (!string.IsNullOrWhiteSpace(openDoc.PathName))
                    {
                        try { openDocPaths.Add(Path.GetFullPath(openDoc.PathName)); } catch { }
                    }
                    if (openDoc.IsWorkshared)
                    {
                        string docCentral = SynchronizationCoordinator.GetCentralModelPath(openDoc);
                        if (string.Equals(SynchronizationCoordinator.ExtractProjectName(docCentral), _projectId, StringComparison.OrdinalIgnoreCase))
                        {
                            openProjectDocs.Add(openDoc);
                            if (openDoc.IsModified)
                            {
                                WorksharingCompatibilityService.RescueOpenDocumentToDesktop(openDoc, _projectId, _currentUser);
                            }
                        }
                    }
                }

                // 2. Open historical .rvt detached, clean Central folder, and SaveAs new clean Central model
                SynchronizationCoordinator.AllowInternalCentralAccess = true;
                try
                {
                    var stagingModelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(stage.StagingRvtPath);
                    var openOpts = new OpenOptions
                    {
                        DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets
                    };

                    var tempDoc = _uiapp.Application.OpenDocumentFile(stagingModelPath, openOpts);
                    try
                    {
                        if (!tempDoc.IsWorkshared)
                        {
                            tempDoc.EnableWorksharing("Shared Levels and Grids", "Workset1");
                        }

                        if (Directory.Exists(centralDir))
                        {
                            foreach (var dir in Directory.GetDirectories(centralDir, "*_backup"))
                            {
                                WorksharingCompatibilityService.SafeDeleteFileAndDirectory(string.Empty, dir);
                            }
                            foreach (var f in Directory.GetFiles(centralDir, "*.rvt"))
                            {
                                WorksharingCompatibilityService.SafeDeleteFileAndDirectory(f, string.Empty);
                            }
                        }
                        Directory.CreateDirectory(centralDir);

                        var saveOpts = new SaveAsOptions { OverwriteExistingFile = true };
                        saveOpts.SetWorksharingOptions(new WorksharingSaveAsOptions { SaveAsCentral = true });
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
                    }
                    finally
                    {
                        tempDoc.Close(false);
                    }
                }
                finally
                {
                    SynchronizationCoordinator.AllowInternalCentralAccess = false;
                }

                WorksharingCompatibilityService.SafeDeleteFileAndDirectory(stage.StagingRvtPath, string.Empty);

                // 3. Upload rebuilt Central (with new CentralEpochId & clean backup increments) to Google Drive
                var uploadPayload = JsonSerializer.Serialize(new
                {
                    ProjectId = _projectId,
                    CentralPath = centralPath,
                    LockToken = stage.LockToken,
                    User = $"{_currentUser} (Rollback rev {selected.Version})",
                    ExpectedBaseVersion = stage.CurrentCloudVersion,
                    ReleaseLockOnFailure = true,
                    IsNewCentralEpoch = true
                });

                var uploadDlg = new SyncProgressDialog(
                    $"Rollback Progetto '{_projectId}' (2/2)",
                    "Caricamento modello centrale ripristinato su Google Drive...",
                    new IpcRequest
                    {
                        Command = IpcCommand.UploadProjectChanges,
                        PayloadJson = uploadPayload
                    },
                    timeoutMs: 1800000);

                uploadDlg.ShowDialog();
                lockReleasedByUpload = true;
                var uploadResp = uploadDlg.Response;

                if (uploadResp == null || !uploadResp.Success)
                {
                    MessageBox.Show(
                        $"Il modello centrale locale è stato ripristinato, ma il caricamento su Google Drive non è riuscito:\n{uploadResp?.ErrorMessage ?? "Errore sconosciuto"}",
                        "Errore Upload Rollback",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }

                // 4. Create a fresh compatible local copy, activate it, and close the superseded local doc(s)
                string newLocalPath = WorksharingCompatibilityService.CreateOrReplaceCompatibleLocal(
                    centralPath,
                    localDir,
                    _projectId,
                    _currentUser,
                    projectDir,
                    openDocPaths,
                    out _);

                var newLocalModelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(newLocalPath);
                SynchronizationCoordinator.ActiveProjectId = _projectId;
                SynchronizationCoordinator.SuppressNextAutoReload = true;
                RecentFilesService.RegisterInRevitRecentFiles(_uiapp.Application.VersionNumber, newLocalPath);
                SynchronizationCoordinator.SuppressNextOpenIntercept = true;
                try
                {
                    _uiapp.OpenAndActivateDocument(
                        newLocalModelPath,
                        new OpenOptions { DetachFromCentralOption = DetachFromCentralOption.DoNotDetach },
                        false);
                }
                finally
                {
                    SynchronizationCoordinator.SuppressNextOpenIntercept = false;
                }

                foreach (var oldDoc in openProjectDocs)
                {
                    string oldPath = oldDoc.PathName;
                    try
                    {
                        if (oldDoc.IsValidObject)
                        {
                            oldDoc.Close(false);
                        }
                    }
                    catch { }

                    if (!string.IsNullOrWhiteSpace(oldPath) && !string.Equals(oldPath, newLocalPath, StringComparison.OrdinalIgnoreCase))
                    {
                        string oldBase = Path.GetFileNameWithoutExtension(oldPath);
                        string oldBackup = Path.Combine(Path.GetDirectoryName(oldPath) ?? localDir, oldBase + "_backup");
                        WorksharingCompatibilityService.SafeDeleteFileAndDirectory(oldPath, oldBackup);
                        WorksharingCompatibilityService.SafeDeleteFileAndDirectory(WorksharingCompatibilityService.GetSidecarPath(oldPath), string.Empty);
                    }
                }

                MessageBox.Show(
                    "Rollback completato con successo!\n\nIl modello centrale su Google Drive è stato ricostruito in modo pulito e la tua nuova copia locale compatibile è già aperta.",
                    "Rollback Completato",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Errore durante il rollback del modello centrale:\n{ex.Message}", "Errore Rollback", MessageBoxButton.OK, MessageBoxImage.Error);
                AppLogger.Error("ProjectHistoryWindow", "Errore durante Rollback", ex);
            }
            finally
            {
                if (!lockReleasedByUpload && !string.IsNullOrEmpty(stage.LockToken))
                {
                    try
                    {
                        await _ipcClient.SendRequestAsync(new IpcRequest
                        {
                            Command = IpcCommand.ReleaseSyncLock,
                            PayloadJson = JsonSerializer.Serialize(new
                            {
                                ProjectId = _projectId,
                                LockToken = stage.LockToken,
                                User = _currentUser
                            })
                        }, timeoutMs: 10000);
                    }
                    catch { }
                }
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await LoadHistoryAsync();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
