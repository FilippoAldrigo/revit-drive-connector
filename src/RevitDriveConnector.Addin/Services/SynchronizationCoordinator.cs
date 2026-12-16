using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using RevitDriveConnector.Addin.UI;
using RevitDriveConnector.Core.IPC;
using RevitDriveConnector.Core.Models;
using RevitDriveConnector.Core.Services.Drive;
using RevitDriveConnector.Core.Utils;

namespace RevitDriveConnector.Addin.Services
{
    public static class SynchronizationCoordinator
    {
        private static readonly NamedPipeIpcClient IpcClient = new();
        private static readonly ConcurrentDictionary<string, (int EpisodeVer, Guid EpisodeGuid, string? EpochId)> OpenSessionLineage = new(StringComparer.OrdinalIgnoreCase);

        public static string? CurrentLockToken { get; private set; }
        public static long? CurrentExpectedBaseVersion { get; private set; }
        public static string? CurrentExpectedBaseHash { get; private set; }
        public static string? ActiveProjectId { get; set; }
        public static bool SuppressNextAutoReload { get; set; } = false;
        public static bool SuppressNextReloadAlignment { get; set; } = false;
        public static bool SuppressNextOpenIntercept { get; set; } = false;
        public static bool AllowInternalCentralAccess { get; set; } = false;
        public static bool CentralAlreadyAlignedForOpening { get; set; } = false;
        public static bool LastSyncCancelled { get; set; } = false;
        public static bool LastUploadFailed { get; set; } = false;
        public static string? LastUploadError { get; set; }
        public static bool IsSynchronizingWithCentral { get; private set; } = false;
        private static bool _pendingMarkerCreatedByCurrentSync = false;
        private static CancellationTokenSource? _heartbeatCts;

        public static bool IsCentralCacheFilePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !IsDriveManagedPath(path)) return false;
            string normalized = path.Replace('/', '\\');
            return normalized.IndexOf("\\Central\\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsLocalCacheFilePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !IsDriveManagedPath(path)) return false;
            string normalized = path.Replace('/', '\\');
            return normalized.IndexOf("\\Local\\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static void OnDocumentOpening(object? sender, DocumentOpeningEventArgs e)
        {
            try
            {
                string path = e.PathName ?? string.Empty;
                if (string.IsNullOrWhiteSpace(path) || !IsDriveManagedPath(path)) return;

                if (IsCentralCacheFilePath(path))
                {
                    if (AllowInternalCentralAccess) return;

                    if (e.Cancellable)
                    {
                        try { e.Cancel(); } catch { }
                    }
                    System.Windows.MessageBox.Show(
                        "Non aprire direttamente il file nella cartella 'Central'!\n\n" +
                        "Per lavorare in sicurezza senza danneggiare il modello condiviso del team, usa sempre 'Apri da Google Drive' dal pannello Drive Connector.",
                        "Drive Connector - Apertura Centrale Bloccata",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                    return;
                }

                if (!IsLocalCacheFilePath(path)) return;

                if (SuppressNextOpenIntercept)
                {
                    SuppressNextOpenIntercept = false;
                    return;
                }

                // Opening from Revit Recent Files or Explorer: align Central from Drive & verify episode compatibility BEFORE Revit opens it!
                string? localDir = Path.GetDirectoryName(path);
                string? projectDir = localDir != null ? Path.GetDirectoryName(localDir) : null;
                if (string.IsNullOrWhiteSpace(projectDir)) return;

                string projectId = Path.GetFileName(projectDir);
                string centralDir = Path.Combine(projectDir, "Central");
                string user = Environment.UserName;
                try
                {
                    var localInfoQuick = BasicFileInfo.Extract(path);
                    if (!string.IsNullOrWhiteSpace(localInfoQuick.Username))
                        user = localInfoQuick.Username;
                }
                catch { }

                var gatekeeper = new SyncGatekeeperDialog(projectId, user);
                bool? gateOk = gatekeeper.ShowDialog();

                if (gatekeeper.HasPendingLocalUpload)
                {
                    string? pendingCentral = Directory.Exists(centralDir)
                        ? Directory.GetFiles(centralDir, "*_Central.rvt").FirstOrDefault() ?? Directory.GetFiles(centralDir, "*.rvt").FirstOrDefault()
                        : null;
                    bool recovered = HandlePendingLocalUploadRecovery(
                        projectId,
                        pendingCentral ?? string.Empty,
                        user,
                        gatekeeper.PendingUploadCanRetryDirectly,
                        gatekeeper.ErrorMessage);
                    if (!recovered)
                    {
                        if (e.Cancellable) try { e.Cancel(); } catch { }
                        return;
                    }

                    // Re-align after pending upload recovery/reset
                    gatekeeper = new SyncGatekeeperDialog(projectId, user);
                    gateOk = gatekeeper.ShowDialog();
                }

                if (gateOk != true || !gatekeeper.IsAlignedAndReady)
                {
                    if (gatekeeper.UserCancelled)
                    {
                        if (e.Cancellable) try { e.Cancel(); } catch { }
                        return;
                    }
                    // Offline or transient failure: let Revit open cached local without auto-reload crash
                    AppLogger.Warn("SynchronizationCoordinator", $"Allineamento pre-apertura non riuscito per '{projectId}': {gatekeeper.ErrorMessage}");
                    return;
                }

                string? centralPath = Directory.Exists(centralDir)
                    ? (Directory.GetFiles(centralDir, $"{projectId}_Central.rvt").FirstOrDefault()
                       ?? Directory.GetFiles(centralDir, "*_Central.rvt").FirstOrDefault()
                       ?? Directory.GetFiles(centralDir, "*.rvt").FirstOrDefault())
                    : null;

                if (string.IsNullOrEmpty(centralPath) || !File.Exists(centralPath)) return;

                var compat = WorksharingCompatibilityService.InspectLocalCompatibility(path, centralPath, projectDir);
                if (compat.IsCompatible)
                {
                    CentralAlreadyAlignedForOpening = true;
                    return;
                }

                AppLogger.Warn("SynchronizationCoordinator", $"Apertura intercettata su copia locale incompatibile '{path}': {compat.Reason}");
                if (e.Cancellable)
                {
                    try { e.Cancel(); } catch { }
                }
                App.QueueAutoHealLocalOpen(centralPath, projectDir, projectId, compat.Reason);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SynchronizationCoordinator", "OnDocumentOpening warning", ex);
            }
        }

        public static void OnDocumentSaving(object? sender, DocumentSavingEventArgs e)
        {
            try
            {
                var doc = e.Document;
                if (doc == null || AllowInternalCentralAccess) return;

                if (IsCentralCacheFilePath(doc.PathName))
                {
                    if (e.Cancellable)
                    {
                        try { e.Cancel(); } catch { }
                    }
                    System.Windows.MessageBox.Show(
                        "Salvataggio diretto sul file centrale bloccato per prevenire corruzioni.\n\nUsa 'Sincronizza Drive' per salvare le modifiche verso il modello centrale.",
                        "Drive Connector - Protezione Centrale",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                }
            }
            catch { }
        }

        public static void RefreshOpenDocumentLineage(Document doc, string? syncedCentralPath = null)
        {
            try
            {
                if (doc == null || !doc.IsWorkshared || doc.IsDetached || string.IsNullOrWhiteSpace(doc.PathName)) return;
                if (!File.Exists(doc.PathName)) return;

                string centralPath = !string.IsNullOrWhiteSpace(syncedCentralPath) ? syncedCentralPath : GetCentralModelPath(doc);
                if (!IsDriveManagedPath(centralPath) && !IsDriveManagedPath(doc.PathName)) return;

                string projectId = ExtractProjectName(centralPath);
                string projectDir = Path.Combine(AppConfig.Load().LocalCachePath, projectId);

                var localInfo = BasicFileInfo.Extract(doc.PathName);
                int epVer = localInfo.LatestCentralVersion;
                Guid epGuid = localInfo.LatestCentralEpisodeGUID;

                if (!string.IsNullOrWhiteSpace(syncedCentralPath) && File.Exists(syncedCentralPath))
                {
                    var centralInfo = BasicFileInfo.Extract(syncedCentralPath);
                    if (centralInfo.LatestCentralVersion >= epVer && centralInfo.LatestCentralEpisodeGUID != Guid.Empty)
                    {
                        epVer = centralInfo.LatestCentralVersion;
                        epGuid = centralInfo.LatestCentralEpisodeGUID;
                    }
                }

                var sidecar = WorksharingCompatibilityService.ReadLocalLineageSidecar(doc.PathName);
                var manifest = WorksharingCompatibilityService.ReadLocalManifest(projectDir);

                OpenSessionLineage[doc.PathName] = (
                    epVer,
                    epGuid,
                    sidecar?.CentralEpochId ?? manifest?.CentralEpochId);
            }
            catch { }
        }

        public static void OnDocumentOpened(object? sender, DocumentOpenedEventArgs e)
        {
            try
            {
                var doc = e.Document;
                if (doc == null || !doc.IsWorkshared) return;

                string centralPath = GetCentralModelPath(doc);
                if (string.IsNullOrEmpty(centralPath)) return;

                string projectId = ExtractProjectName(centralPath);
                if (IsDriveManagedPath(centralPath))
                {
                    ActiveProjectId = projectId;
                    RefreshOpenDocumentLineage(doc);
                }

                string title = doc.Title;
                string user = doc.Application.Username;

                _ = Task.Run(async () =>
                {
                    await IpcClient.SendRequestAsync(new IpcRequest
                    {
                        Command = IpcCommand.NotifyDocumentOpened,
                        PayloadJson = JsonSerializer.Serialize(new
                        {
                            ProjectId = projectId,
                            DocumentTitle = title,
                            CentralPath = centralPath,
                            User = user,
                            Machine = Environment.MachineName
                        })
                    }, timeoutMs: 15000);
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SynchronizationCoordinator", "OnDocumentOpened warning", ex);
            }
        }

        public static void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
        {
            try
            {
                var doc = e.Document;
                if (doc == null) return;

                if (!string.IsNullOrWhiteSpace(doc.PathName))
                {
                    OpenSessionLineage.TryRemove(doc.PathName, out _);
                }

                LiveElementLockService.OnDocumentClosing(doc);

                string centralPath = doc.IsWorkshared ? GetCentralModelPath(doc) : string.Empty;
                string projectId = !string.IsNullOrEmpty(centralPath) ? ExtractProjectName(centralPath) : doc.Title;
                string title = doc.Title;
                string user = doc.Application.Username;

                _ = Task.Run(async () =>
                {
                    await IpcClient.SendRequestAsync(new IpcRequest
                    {
                        Command = IpcCommand.NotifyDocumentClosed,
                        PayloadJson = JsonSerializer.Serialize(new
                        {
                            ProjectId = projectId,
                            DocumentTitle = title,
                            User = user,
                            Machine = Environment.MachineName
                        })
                    }, timeoutMs: 10000);
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SynchronizationCoordinator", "OnDocumentClosing warning", ex);
            }
        }

        public static void OnDocumentReloadingLatest(object? sender, DocumentReloadingLatestEventArgs e)
        {
            var doc = e.Document;
            if (doc == null || !doc.IsWorkshared) return;

            string centralPath = GetCentralModelPath(doc);
            if (!IsDriveManagedPath(centralPath)) return;

            if (IsSynchronizingWithCentral)
            {
                // Central has already been locked and aligned by OnDocumentSynchronizingWithCentral.
                // Never re-enter SyncGatekeeperDialog or pending_upload recovery mid-sync.
                LiveElementLockService.IsSyncOrReloadActive = true;
                return;
            }

            if (SuppressNextReloadAlignment)
            {
                SuppressNextReloadAlignment = false;
                return;
            }

            if (!AlignCentralFromCloudSync(doc))
            {
                LiveElementLockService.IsSyncOrReloadActive = false;
                if (e.Cancellable)
                {
                    try { e.Cancel(); } catch { }
                }
                System.Windows.MessageBox.Show(
                    "Impossibile scaricare l'allineamento aggiornato da Google Drive per eseguire 'Ricarica Ultime Modifiche'. Verifica la connessione, l'account Google o eventuali upload locali pendenti.",
                    "Drive Connector - Errore Allineamento",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
            }
            else
            {
                LiveElementLockService.IsSyncOrReloadActive = true;
            }
        }

        public static bool AlignCentralFromCloudSync(Document doc)
        {
            try
            {
                string centralPath = GetCentralModelPath(doc);
                if (!IsDriveManagedPath(centralPath)) return true;

                string projectId = ExtractProjectName(centralPath);
                string user = doc.Application.Username;

                var gatekeeper = new SyncGatekeeperDialog(projectId, user);
                bool? gateResult = gatekeeper.ShowDialog();
                if (gateResult == true && gatekeeper.IsAlignedAndReady)
                {
                    return true;
                }

                if (gatekeeper.HasPendingLocalUpload)
                {
                    return HandlePendingLocalUploadRecovery(projectId, centralPath, user, gatekeeper.PendingUploadCanRetryDirectly, gatekeeper.ErrorMessage);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SynchronizationCoordinator", "AlignCentralFromCloudSync warning", ex);
            }

            return false;
        }

        private static void StartLockHeartbeat(string projectId, string lockToken, string user)
        {
            StopLockHeartbeat();
            _heartbeatCts = new CancellationTokenSource();
            var ct = _heartbeatCts.Token;

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(20000, ct);
                        if (ct.IsCancellationRequested) break;

                        await IpcClient.SendRequestAsync(new IpcRequest
                        {
                            Command = IpcCommand.HeartbeatSyncLock,
                            PayloadJson = JsonSerializer.Serialize(new
                            {
                                ProjectId = projectId,
                                LockToken = lockToken,
                                User = user
                            })
                        }, timeoutMs: 25000, ct: ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("SynchronizationCoordinator", "Heartbeat tick warning", ex);
                    }
                }
            }, ct);
        }

        private static void StopLockHeartbeat()
        {
            try
            {
                _heartbeatCts?.Cancel();
                _heartbeatCts?.Dispose();
            }
            catch { }
            finally
            {
                _heartbeatCts = null;
            }
        }

        public static void OnDocumentSynchronizingWithCentral(object? sender, DocumentSynchronizingWithCentralEventArgs e)
        {
            var doc = e.Document;
            if (doc == null || !doc.IsWorkshared) return;

            string centralPath = GetCentralModelPath(doc);
            if (!IsDriveManagedPath(centralPath)) return;

            LastSyncCancelled = false;
            LastUploadFailed = false;
            LastUploadError = null;
            IsSynchronizingWithCentral = false;
            _pendingMarkerCreatedByCurrentSync = false;
            CurrentExpectedBaseVersion = null;
            CurrentExpectedBaseHash = null;

            string projectId = ExtractProjectName(centralPath);
            string user = doc.Application.Username;
            string localProjectDir = Path.Combine(AppConfig.Load().LocalCachePath, projectId);

            try
            {
                // -1. Pre-flight Check: Google OAuth token validation & disk space check BEFORE any local or cloud work!
                try
                {
                    var preTask = Task.Run(() => IpcClient.SendRequestAsync(new IpcRequest
                    {
                        Command = IpcCommand.PreflightCheck,
                        PayloadJson = JsonSerializer.Serialize(new PreflightCheckRequest
                        {
                            ProjectId = projectId,
                            MinRequiredFreeBytes = 2L * 1024 * 1024 * 1024 // 2 GB minimum free
                        })
                    }, timeoutMs: 12000));
                    preTask.Wait();
                    var preResp = preTask.Result;

                    if (!preResp.Success || string.IsNullOrEmpty(preResp.DataJson))
                    {
                        LastSyncCancelled = true;
                        if (e.Cancellable) try { e.Cancel(); } catch { }
                        System.Windows.MessageBox.Show(
                            $"Controllo preliminare Google Drive fallito:\n{preResp.ErrorMessage ?? "Connessione non disponibile"}\n\n" +
                            "La sincronizzazione locale è stata bloccata preventivamente per proteggere l'integrità del modello centrale.",
                            "Pre-flight Drive Sync Fallito",
                            System.Windows.MessageBoxButton.OK,
                            System.Windows.MessageBoxImage.Warning);
                        return;
                    }

                    var preResult = JsonSerializer.Deserialize<PreflightCheckResult>(preResp.DataJson);
                    if (preResult == null || !preResult.Success)
                    {
                        LastSyncCancelled = true;
                        if (e.Cancellable) try { e.Cancel(); } catch { }
                        System.Windows.MessageBox.Show(
                            $"Pre-flight Check Google Drive non superato:\n\n{preResult?.ErrorMessage ?? "Autenticazione o spazio disco non validi."}\n\n" +
                            "La sincronizzazione è stata bloccata prima di qualsiasi modifica locale per prevenire incompatibilità di versione.",
                            "Pre-flight Check Drive Connector",
                            System.Windows.MessageBoxButton.OK,
                            System.Windows.MessageBoxImage.Warning);
                        return;
                    }

                    // Background intelligent disk cleanup (removes old temp and expired snapshots)
                    _ = Task.Run(() => IpcClient.SendRequestAsync(new IpcRequest { Command = IpcCommand.RunDiskCleanup }, timeoutMs: 15000));
                }
                catch (Exception pEx)
                {
                    AppLogger.Warn("SynchronizationCoordinator", "Preflight check warning", pEx);
                }

                // 0. Check for pending un-uploaded local sync BEFORE doing anything destructive!
                var pending = CentralSnapshotHelper.ReadPendingUpload(localProjectDir);
                if (pending != null)
                {
                    bool recovered = HandlePendingLocalUploadRecovery(projectId, centralPath, user, canRetryDirectlyHint: null, detailMessage: pending.LastError);
                    if (!recovered)
                    {
                        LastSyncCancelled = true;
                        if (e.Cancellable) try { e.Cancel(); } catch { }
                        return;
                    }
                }

                // 1. Acquire distributed Google Drive sync lock
                var cfg = AppConfig.Load();
                var lockRequest = new LockRequest
                {
                    ProjectId = projectId,
                    User = user,
                    Machine = Environment.MachineName,
                    TimeoutSeconds = Math.Max(180, cfg.SyncTimeoutSeconds)
                };

                var respTask = Task.Run(() => IpcClient.SendRequestAsync(new IpcRequest
                {
                    Command = IpcCommand.AcquireSyncLock,
                    PayloadJson = JsonSerializer.Serialize(lockRequest)
                }, timeoutMs: 30000));
                respTask.Wait();
                var resp = respTask.Result;

                if (!resp.Success || string.IsNullOrEmpty(resp.DataJson))
                {
                    LastSyncCancelled = true;
                    if (e.Cancellable) try { e.Cancel(); } catch { }
                    System.Windows.MessageBox.Show(
                        $"Impossibile acquisire il lock di sincronizzazione con Google Drive:\n{resp.ErrorMessage ?? "Risposta vuota"}\n\nLa sincronizzazione è stata annullata per proteggere il modello.",
                        "Drive Sync Bloccato",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                    return;
                }

                var lockResp = JsonSerializer.Deserialize<LockResponse>(resp.DataJson);
                if (lockResp == null || lockResp.Status != SyncLockStatus.LockAcquired)
                {
                    LastSyncCancelled = true;
                    if (e.Cancellable) try { e.Cancel(); } catch { }
                    string holder = lockResp?.CurrentHolder ?? "un altro utente";
                    string msg = !string.IsNullOrWhiteSpace(lockResp?.Message)
                        ? lockResp.Message
                        : $"Il progetto è attualmente in fase di sincronizzazione da parte di: {holder} ({lockResp?.CurrentHolderMachine}).\n\nAttendi qualche secondo che termini e riprova.";
                    System.Windows.MessageBox.Show(
                        msg,
                        "Drive Sync Occupato",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Information);
                    return;
                }

                CurrentLockToken = lockResp.LockToken;
                StartLockHeartbeat(projectId, CurrentLockToken ?? "", user);

                // 2. Align local Central cache with Google Drive (showing live progress)
                var gatekeeper = new SyncGatekeeperDialog(projectId, user);
                bool? gateResult = gatekeeper.ShowDialog();

                if (gateResult != true || !gatekeeper.IsAlignedAndReady)
                {
                    StopLockHeartbeat();
                    string tokenToRelease = CurrentLockToken ?? "";
                    CurrentLockToken = null;
                    CurrentExpectedBaseVersion = null;
                    CurrentExpectedBaseHash = null;
                    LastSyncCancelled = true;

                    if (e.Cancellable) try { e.Cancel(); } catch { }
                    ReleaseLockSync(projectId, tokenToRelease, user);

                    if (!gatekeeper.UserCancelled)
                    {
                        string detail = !string.IsNullOrWhiteSpace(gatekeeper.ErrorMessage)
                            ? $"\n\nDettaglio: {gatekeeper.ErrorMessage}"
                            : "";
                        System.Windows.MessageBox.Show(
                            $"La sincronizzazione è stata interrotta per proteggere l'integrità del modello (i file di Google Drive non sono allineati). Riprova tra qualche istante.{detail}",
                            "Sincronizzazione Annullata",
                            System.Windows.MessageBoxButton.OK,
                            System.Windows.MessageBoxImage.Warning);
                    }
                    return;
                }

                CurrentExpectedBaseVersion = gatekeeper.CloudVersion;
                CurrentExpectedBaseHash = gatekeeper.ExpectedHash;

                // 2.5 Compatibility guard: verify open local session shares unbroken ancestry with aligned Central (blocks post-rollback / forked syncs)
                if (!VerifyOpenSessionCompatible(doc, centralPath, localProjectDir, out string compatReason))
                {
                    StopLockHeartbeat();
                    string tokenToRelease = CurrentLockToken ?? "";
                    CurrentLockToken = null;
                    CurrentExpectedBaseVersion = null;
                    CurrentExpectedBaseHash = null;
                    LastSyncCancelled = true;

                    if (e.Cancellable) try { e.Cancel(); } catch { }
                    ReleaseLockSync(projectId, tokenToRelease, user);

                    string? rescuedCopy = WorksharingCompatibilityService.RescueOpenDocumentToDesktop(doc, projectId, user);
                    string rescueNote = !string.IsNullOrEmpty(rescuedCopy)
                        ? $"\n\nUna copia di sicurezza del tuo lavoro locale è stata salvata automaticamente sul Desktop:\n{rescuedCopy}"
                        : "\n\nUsa 'File → Salva con nome' in Revit se vuoi conservare una copia separata delle modifiche.";

                    System.Windows.MessageBox.Show(
                        $"Sincronizzazione annullata preventivamente per evitare l'errore 'Modello centrale incompatibile':\n\n{compatReason}" +
                        rescueNote +
                        "\n\nChiudi questo modello locale e riapri il progetto da 'Apri da Google Drive' spuntando 'Crea nuovo locale'.",
                        "Drive Connector - Modello Locale Non Allineato",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                    return;
                }

                // 3. Anti-corruption safeguard: snapshot & mark pending upload BEFORE Revit mutates local Central!
                CentralSnapshotHelper.CreatePreSyncSnapshot(localProjectDir);
                CentralSnapshotHelper.MarkPendingUpload(localProjectDir, new PendingUploadMarker
                {
                    ProjectId = projectId,
                    CentralPath = centralPath,
                    User = user,
                    ExpectedBaseVersion = CurrentExpectedBaseVersion,
                    ExpectedBaseHash = CurrentExpectedBaseHash,
                    CreatedAtUtc = DateTime.UtcNow
                });

                _pendingMarkerCreatedByCurrentSync = true;
                IsSynchronizingWithCentral = true;
                LiveElementLockService.IsSyncOrReloadActive = true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("SynchronizationCoordinator", $"Errore critico pre-sync su '{projectId}'", ex);
                IsSynchronizingWithCentral = false;
                if (_pendingMarkerCreatedByCurrentSync)
                {
                    CentralSnapshotHelper.ClearPendingUpload(localProjectDir);
                    _pendingMarkerCreatedByCurrentSync = false;
                }
                LiveElementLockService.IsSyncOrReloadActive = false;
                StopLockHeartbeat();
                string tokenToRelease = CurrentLockToken ?? "";
                CurrentLockToken = null;
                CurrentExpectedBaseVersion = null;
                CurrentExpectedBaseHash = null;
                LastSyncCancelled = true;

                if (!string.IsNullOrEmpty(tokenToRelease))
                {
                    try { ReleaseLockSync(projectId, tokenToRelease, user); } catch { }
                }

                if (e.Cancellable) try { e.Cancel(); } catch { }
                System.Windows.MessageBox.Show(
                    $"Errore critico durante la pre-sincronizzazione: {ex.Message}",
                    "Errore Drive Connector",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
        }

        private static bool VerifyOpenSessionCompatible(Document doc, string centralPath, string localProjectDir, out string reason)
        {
            reason = string.Empty;
            try
            {
                if (doc == null || doc.IsDetached || string.IsNullOrWhiteSpace(doc.PathName) || !File.Exists(doc.PathName))
                {
                    return true;
                }

                if (OpenSessionLineage.TryGetValue(doc.PathName, out var session))
                {
                    var compat = WorksharingCompatibilityService.InspectLocalCompatibility(
                        doc.PathName,
                        centralPath,
                        localProjectDir,
                        overrideLocalEpVer: session.EpisodeVer > 0 ? session.EpisodeVer : null,
                        overrideLocalEpGuid: session.EpisodeGuid != Guid.Empty ? session.EpisodeGuid : null,
                        overrideLocalEpochId: session.EpochId);
                    reason = compat.Reason;
                    return compat.IsCompatible;
                }

                var directCompat = WorksharingCompatibilityService.InspectLocalCompatibility(doc.PathName, centralPath, localProjectDir);
                reason = directCompat.Reason;
                return directCompat.IsCompatible;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SynchronizationCoordinator", "VerifyOpenSessionCompatible warning", ex);
                return true;
            }
        }

        public static void OnDocumentSynchronizedWithCentral(object? sender, DocumentSynchronizedWithCentralEventArgs e)
        {
            // CRITICAL FIX: DO NOT stop the lock heartbeat before the cloud upload completes!
            // Keep the distributed lock alive throughout the entire chunked upload (critical for 500 MB - 1 GB models).
            string token = CurrentLockToken ?? string.Empty;
            long? expectedBaseVersion = CurrentExpectedBaseVersion;
            string? expectedBaseHash = CurrentExpectedBaseHash;
            bool createdPendingMarkerThisSync = _pendingMarkerCreatedByCurrentSync;
            _pendingMarkerCreatedByCurrentSync = false;
            CurrentLockToken = null;
            CurrentExpectedBaseVersion = null;
            CurrentExpectedBaseHash = null;

            try
            {
                var doc = e.Document;
                if (doc == null || !doc.IsWorkshared) return;

                string centralPath = GetCentralModelPath(doc);
                if (!IsDriveManagedPath(centralPath)) return;

                string projectId = ExtractProjectName(centralPath);
                string user = doc.Application.Username;
                string localProjectDir = Path.Combine(AppConfig.Load().LocalCachePath, projectId);

                if (LastSyncCancelled)
                {
                    LastSyncCancelled = false;
                    if (createdPendingMarkerThisSync)
                    {
                        CentralSnapshotHelper.ClearPendingUpload(localProjectDir);
                    }
                    if (!string.IsNullOrEmpty(token)) ReleaseLockSync(projectId, token, user);
                    return;
                }

                if (e.Status != RevitAPIEventStatus.Succeeded)
                {
                    LastSyncCancelled = e.Status == RevitAPIEventStatus.Cancelled;
                    LastUploadFailed = e.Status == RevitAPIEventStatus.Failed;
                    LastUploadError = $"Sincronizzazione Revit non completata ({e.Status}).";
                    if (createdPendingMarkerThisSync)
                    {
                        CentralSnapshotHelper.ClearPendingUpload(localProjectDir);
                    }
                    if (!string.IsNullOrEmpty(token)) ReleaseLockSync(projectId, token, user);
                    return;
                }

                // Upload with live chunked progress window and interactive retry loop if network fails!
                bool uploaded = ExecuteUploadWithProgressAndRetry(
                    projectId,
                    centralPath,
                    user,
                    token,
                    expectedBaseVersion,
                    expectedBaseHash,
                    localProjectDir);

                if (uploaded)
                {
                    WorksharingCompatibilityService.WriteLocalLineageSidecar(doc.PathName, centralPath, localProjectDir);
                    RefreshOpenDocumentLineage(doc, centralPath);
                    LiveElementLockService.OnDocumentSynchronized(doc);
                }
            }
            finally
            {
                IsSynchronizingWithCentral = false;
                StopLockHeartbeat();
                LiveElementLockService.IsSyncOrReloadActive = false;
            }
        }

        /// <summary>
        /// Uploads local Central changes using SyncProgressDialog (chunked resumable + progress bar).
        /// Keeps the cloud lock alive across transient retries (ReleaseLockOnFailure=false) so teammates
        /// cannot sneak in during a Wi-Fi blip, and releases the lock cleanly if aborted or conflicted.
        /// </summary>
        private static bool ExecuteUploadWithProgressAndRetry(
            string projectId,
            string centralPath,
            string user,
            string activeLockToken,
            long? expectedBaseVersion,
            string? expectedBaseHash,
            string localProjectDir)
        {
            string currentToken = activeLockToken;

            try
            {
                while (true)
                {
                    try
                    {
                        if (string.IsNullOrEmpty(currentToken))
                        {
                            var cfg = AppConfig.Load();
                            var lockTask = Task.Run(() => IpcClient.SendRequestAsync(new IpcRequest
                            {
                                Command = IpcCommand.AcquireSyncLock,
                                PayloadJson = JsonSerializer.Serialize(new LockRequest
                                {
                                    ProjectId = projectId,
                                    User = user,
                                    Machine = Environment.MachineName,
                                    TimeoutSeconds = Math.Max(180, cfg.SyncTimeoutSeconds)
                                })
                            }, timeoutMs: 30000));
                            lockTask.Wait();
                            var lockResp = lockTask.Result.Success && !string.IsNullOrEmpty(lockTask.Result.DataJson)
                                ? JsonSerializer.Deserialize<LockResponse>(lockTask.Result.DataJson)
                                : null;

                            if (lockResp == null || lockResp.Status != SyncLockStatus.LockAcquired || string.IsNullOrEmpty(lockResp.LockToken))
                            {
                                LastUploadFailed = true;
                                LastUploadError = lockResp?.Message ?? lockTask.Result.ErrorMessage ?? "Impossibile riacquisire il lock su Google Drive.";
                                var askBusy = System.Windows.MessageBox.Show(
                                    $"Impossibile riprendere l'upload su Google Drive:\n{LastUploadError}\n\nVuoi riprovare adesso? (Scegli 'No' per mantenere il salvataggio locale in attesa di ripresa successiva).",
                                    "Ripresa Upload Drive",
                                    System.Windows.MessageBoxButton.YesNo,
                                    System.Windows.MessageBoxImage.Warning);
                                if (askBusy == System.Windows.MessageBoxResult.Yes) continue;
                                return false;
                            }

                            currentToken = lockResp.LockToken;
                            StartLockHeartbeat(projectId, currentToken, user);
                        }

                        var uploadPayload = JsonSerializer.Serialize(new
                        {
                            ProjectId = projectId,
                            CentralPath = centralPath,
                            LockToken = currentToken,
                            User = user,
                            ExpectedBaseVersion = expectedBaseVersion,
                            ExpectedBaseHash = expectedBaseHash,
                            ReleaseLockOnFailure = false
                        });

                        var uploadDlg = new SyncProgressDialog(
                            $"Google Drive Connector - Upload '{projectId}'",
                            "Caricamento modifiche su Google Drive (chunked resumable)...",
                            new IpcRequest
                            {
                                Command = IpcCommand.UploadProjectChanges,
                                PayloadJson = uploadPayload
                            },
                            timeoutMs: 1800000); // 30 minutes max for 1 GB models on slow uplinks

                        uploadDlg.ShowDialog();
                        var uploadResp = uploadDlg.Response;

                        if (uploadResp != null && uploadResp.Success)
                        {
                            // LocalServiceEngine released the lock on success
                            currentToken = string.Empty;
                            LastUploadFailed = false;
                            LastUploadError = null;
                            CentralSnapshotHelper.ClearPendingUpload(localProjectDir);
                            return true;
                        }

                        string err = uploadResp?.ErrorMessage ?? "Errore sconosciuto durante l'upload su Google Drive.";
                        LastUploadFailed = true;
                        LastUploadError = err;

                        // If the lock itself expired or was stolen/broken, clear currentToken so retry reacquires a fresh lock
                        if (err.Contains("lock", StringComparison.OrdinalIgnoreCase) &&
                            (err.Contains("scaduto", StringComparison.OrdinalIgnoreCase) ||
                             err.Contains("appartiene", StringComparison.OrdinalIgnoreCase) ||
                             err.Contains("rimosso", StringComparison.OrdinalIgnoreCase)))
                        {
                            currentToken = string.Empty;
                        }

                        // Update marker with last error so next sync knows NOT to overwrite Central!
                        CentralSnapshotHelper.MarkPendingUpload(localProjectDir, new PendingUploadMarker
                        {
                            ProjectId = projectId,
                            CentralPath = centralPath,
                            User = user,
                            ExpectedBaseVersion = expectedBaseVersion,
                            ExpectedBaseHash = expectedBaseHash,
                            CreatedAtUtc = DateTime.UtcNow,
                            LastError = err
                        });

                        bool isConflict = err.Contains("CONFLITTO RILEVATO", StringComparison.OrdinalIgnoreCase);
                        if (isConflict)
                        {
                            System.Windows.MessageBox.Show(
                                $"La sincronizzazione locale in Revit è avvenuta, ma il caricamento su Google Drive è stato bloccato per conflitto:\n\n{err}\n\n" +
                                "Le tue modifiche sono conservate nel modello locale. Salva una copia di backup del file se necessario prima di riallinearti all'ultima versione del team.",
                                "Conflitto Upload Google Drive",
                                System.Windows.MessageBoxButton.OK,
                                System.Windows.MessageBoxImage.Warning);
                            return false;
                        }

                        var retryChoice = System.Windows.MessageBox.Show(
                            $"La sincronizzazione locale in Revit è riuscita, ma il caricamento su Google Drive è stato interrotto:\n\n{err}\n\n" +
                            "IMPORTANTE: Il lock sul progetto resta riservato per te. Premi 'Sì' per RIPROVARE SUBITO l'upload su Google Drive.",
                            "Upload Drive Interrotto - Riprova",
                            System.Windows.MessageBoxButton.YesNo,
                            System.Windows.MessageBoxImage.Warning);

                        if (retryChoice != System.Windows.MessageBoxResult.Yes)
                        {
                            return false;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("SynchronizationCoordinator", $"Eccezione durante upload '{projectId}'", ex);
                        LastUploadFailed = true;
                        LastUploadError = ex.Message;

                        var retryChoice = System.Windows.MessageBox.Show(
                            $"Errore durante il caricamento su Google Drive:\n{ex.Message}\n\nVuoi riprovare subito l'upload per completare la sincronizzazione in sicurezza?",
                            "Avviso Upload Drive",
                            System.Windows.MessageBoxButton.YesNo,
                            System.Windows.MessageBoxImage.Warning);

                        if (retryChoice != System.Windows.MessageBoxResult.Yes)
                        {
                            return false;
                        }
                    }
                }
            }
            finally
            {
                if (!string.IsNullOrEmpty(currentToken))
                {
                    ReleaseLockSync(projectId, currentToken, user);
                }
            }
        }

        private static bool HandlePendingLocalUploadRecovery(
            string projectId,
            string centralPath,
            string user,
            bool? canRetryDirectlyHint,
            string? detailMessage)
        {
            string localProjectDir = Path.Combine(AppConfig.Load().LocalCachePath, projectId);
            var pending = CentralSnapshotHelper.ReadPendingUpload(localProjectDir);
            if (pending == null) return true;

            bool canRetry;
            if (canRetryDirectlyHint.HasValue)
            {
                canRetry = canRetryDirectlyHint.Value;
            }
            else
            {
                canRetry = !(pending.LastError?.Contains("CONFLITTO RILEVATO", StringComparison.OrdinalIgnoreCase) ?? false);
                try
                {
                    var verifyTask = Task.Run(() => IpcClient.SendRequestAsync(new IpcRequest
                    {
                        Command = IpcCommand.VerifySyncIntegrity,
                        PayloadJson = JsonSerializer.Serialize(new
                        {
                            ProjectId = projectId,
                            User = user
                        })
                    }, timeoutMs: 20000));
                    verifyTask.Wait();
                    var verifyResp = verifyTask.Result;
                    if (verifyResp.Success && !string.IsNullOrEmpty(verifyResp.DataJson))
                    {
                        var integrity = JsonSerializer.Deserialize<SyncIntegrityResult>(verifyResp.DataJson);
                        if (integrity != null && integrity.HasPendingLocalUpload)
                        {
                            canRetry = integrity.PendingUploadCanRetryDirectly;
                            if (!string.IsNullOrWhiteSpace(integrity.Message))
                            {
                                detailMessage = integrity.Message;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("SynchronizationCoordinator", "Impossibile verificare lo stato cloud per pending_upload", ex);
                }
            }

            if (canRetry)
            {
                var choice = System.Windows.MessageBox.Show(
                    $"È stata rilevata una sincronizzazione locale precedente di '{pending.User}' (basata su v{pending.ExpectedBaseVersion}) che non era stata caricata su Google Drive.\n\n" +
                    "• Premi 'Sì' per COMPLETARE ORA l'upload pendente su Google Drive (consigliato: salva tutte le tue modifiche ed evita l'incompatibilità locale/centrale).\n" +
                    "• Premi 'No' per annullare l'operazione senza toccare i file.",
                    "Drive Connector - Upload Pendente Rilevato",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question);

                if (choice == System.Windows.MessageBoxResult.Yes)
                {
                    try
                    {
                        return ExecuteUploadWithProgressAndRetry(
                            projectId,
                            string.IsNullOrEmpty(pending.CentralPath) ? centralPath : pending.CentralPath,
                            user,
                            string.Empty,
                            pending.ExpectedBaseVersion,
                            pending.ExpectedBaseHash,
                            localProjectDir);
                    }
                    finally
                    {
                        StopLockHeartbeat();
                    }
                }

                return false;
            }
            else
            {
                string msgHeader = !string.IsNullOrWhiteSpace(detailMessage)
                    ? detailMessage
                    : $"La sincronizzazione locale precedente (basata su v{pending.ExpectedBaseVersion}) non era stata caricata su Google Drive e nel frattempo il modello su Drive è avanzato.";

                var choice = System.Windows.MessageBox.Show(
                    $"{msgHeader}\n\n" +
                    "Per non perdere il tuo lavoro:\n" +
                    "1) Usa 'File → Salva con nome' in Revit per salvare una copia di sicurezza delle tue modifiche.\n" +
                    "2) Poi chiudi il file e riapri il progetto da 'Apri da Google Drive' spuntando 'Crea nuovo locale'.\n\n" +
                    "Vuoi resettare lo stato di upload pendente locale ORA? (Scegli 'No' se devi prima salvare una copia del tuo file).",
                    "Drive Connector - Conflitto Upload Pendente",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning);

                if (choice == System.Windows.MessageBoxResult.Yes)
                {
                    CentralSnapshotHelper.ClearPendingUpload(localProjectDir);
                    System.Windows.MessageBox.Show(
                        "Stato di upload pendente locale resettato.\n\n" +
                        "La sincronizzazione corrente è stata annullata per evitare errori di 'Modello centrale incompatibile'. " +
                        "Chiudi questo modello locale e riapri il progetto da 'Apri da Google Drive' con 'Crea nuovo locale' spuntato.",
                        "Drive Connector - Riapertura Richiesta",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Information);
                    return false;
                }
                return false;
            }
        }

        private static void ReleaseLockSync(string projectId, string lockToken, string user)
        {
            try
            {
                var t = Task.Run(() => IpcClient.SendRequestAsync(new IpcRequest
                {
                    Command = IpcCommand.ReleaseSyncLock,
                    PayloadJson = JsonSerializer.Serialize(new
                    {
                        ProjectId = projectId,
                        LockToken = lockToken,
                        User = user
                    })
                }, timeoutMs: 10000));
                t.Wait();
            }
            catch { }
        }

        /// <summary>
        /// Safely executes an operation on the central model (e.g., Relinquish/Checkout):
        /// acquires cloud lock, keeps heartbeat alive through upload, aligns from Drive, reloads local,
        /// executes Revit action, and uploads changes with optimistic concurrency verification.
        /// </summary>
        public static bool ExecuteLockedCentralOperation(
            Document doc,
            Func<bool> revitAction,
            out string errorMessage,
            bool reloadIfCloudUpdated = true)
        {
            errorMessage = string.Empty;
            if (doc == null || !doc.IsWorkshared)
            {
                errorMessage = "Il documento non è condiviso.";
                return false;
            }

            string centralPath = GetCentralModelPath(doc);
            if (!IsDriveManagedPath(centralPath))
            {
                try
                {
                    revitAction();
                    return true;
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    return false;
                }
            }

            string projectId = ExtractProjectName(centralPath);
            string user = doc.Application.Username;
            string localProjectDir = Path.Combine(AppConfig.Load().LocalCachePath, projectId);
            string? lockToken = null;
            bool lockHandledByUpload = false;

            try
            {
                var cfg = AppConfig.Load();
                var lockReq = new LockRequest
                {
                    ProjectId = projectId,
                    User = user,
                    Machine = Environment.MachineName,
                    TimeoutSeconds = Math.Max(180, cfg.SyncTimeoutSeconds)
                };

                var lockTask = Task.Run(() => IpcClient.SendRequestAsync(new IpcRequest
                {
                    Command = IpcCommand.AcquireSyncLock,
                    PayloadJson = JsonSerializer.Serialize(lockReq)
                }, timeoutMs: 30000));
                lockTask.Wait();
                var lockIpcResp = lockTask.Result;

                if (!lockIpcResp.Success || string.IsNullOrEmpty(lockIpcResp.DataJson))
                {
                    errorMessage = lockIpcResp.ErrorMessage ?? "Impossibile acquisire il lock di sincronizzazione su Google Drive.";
                    return false;
                }

                var lockResp = JsonSerializer.Deserialize<LockResponse>(lockIpcResp.DataJson);
                if (lockResp == null || lockResp.Status != SyncLockStatus.LockAcquired || string.IsNullOrEmpty(lockResp.LockToken))
                {
                    errorMessage = !string.IsNullOrWhiteSpace(lockResp?.Message)
                        ? lockResp.Message
                        : $"Progetto occupato da {lockResp?.CurrentHolder ?? "un altro utente"}. Riprova tra qualche secondo.";
                    return false;
                }

                lockToken = lockResp.LockToken;
                StartLockHeartbeat(projectId, lockToken, user);

                var gatekeeper = new SyncGatekeeperDialog(projectId, user);
                bool? gateOk = gatekeeper.ShowDialog();
                if (gateOk != true || !gatekeeper.IsAlignedAndReady)
                {
                    errorMessage = gatekeeper.ErrorMessage ?? "Allineamento da Google Drive annullato o fallito.";
                    return false;
                }

                if (!VerifyOpenSessionCompatible(doc, centralPath, localProjectDir, out string compatReason))
                {
                    errorMessage = $"Modello locale non allineato al centrale ({compatReason}). Chiudi il modello e riaprilo da 'Apri da Google Drive' spuntando 'Crea nuovo locale'.";
                    return false;
                }

                if (gatekeeper.WasUpdatedFromCloud || reloadIfCloudUpdated)
                {
                    try
                    {
                        SuppressNextReloadAlignment = true;
                        LiveElementLockService.IsSyncOrReloadActive = true;
                        doc.ReloadLatest(new ReloadLatestOptions());
                        RefreshOpenDocumentLineage(doc, centralPath);
                    }
                    catch (Exception reloadEx)
                    {
                        errorMessage = $"Impossibile aggiornare il modello locale con le modifiche del collega prima dell'operazione ({reloadEx.Message}). Esegui prima 'Sincronizza Drive STC'.";
                        return false;
                    }
                    finally
                    {
                        SuppressNextReloadAlignment = false;
                        LiveElementLockService.IsSyncOrReloadActive = false;
                    }
                }

                CentralSnapshotHelper.CreatePreSyncSnapshot(localProjectDir);
                CentralSnapshotHelper.MarkPendingUpload(localProjectDir, new PendingUploadMarker
                {
                    ProjectId = projectId,
                    CentralPath = centralPath,
                    User = user,
                    ExpectedBaseVersion = gatekeeper.CloudVersion,
                    ExpectedBaseHash = gatekeeper.ExpectedHash,
                    CreatedAtUtc = DateTime.UtcNow
                });

                bool shouldUpload;
                IsSynchronizingWithCentral = true;
                LiveElementLockService.IsSyncOrReloadActive = true;
                try
                {
                    shouldUpload = revitAction();
                }
                finally
                {
                    IsSynchronizingWithCentral = false;
                    LiveElementLockService.IsSyncOrReloadActive = false;
                }
                if (!shouldUpload)
                {
                    CentralSnapshotHelper.ClearPendingUpload(localProjectDir);
                    LiveElementLockService.OnDocumentSynchronized(doc);
                    return true;
                }

                lockHandledByUpload = true;
                bool ok = ExecuteUploadWithProgressAndRetry(
                    projectId,
                    centralPath,
                    user,
                    lockToken,
                    gatekeeper.CloudVersion,
                    gatekeeper.ExpectedHash,
                    localProjectDir);

                if (!ok)
                {
                    errorMessage = LastUploadError ?? "Errore durante il caricamento su Google Drive.";
                    return false;
                }

                WorksharingCompatibilityService.WriteLocalLineageSidecar(doc.PathName, centralPath, localProjectDir);
                RefreshOpenDocumentLineage(doc, centralPath);
                LiveElementLockService.OnDocumentSynchronized(doc);
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            finally
            {
                StopLockHeartbeat();
                if (!lockHandledByUpload && !string.IsNullOrEmpty(lockToken))
                {
                    ReleaseLockSync(projectId, lockToken, user);
                }
            }
        }

        public static string ExtractProjectName(string centralPath)
        {
            try
            {
                if (!string.IsNullOrEmpty(centralPath))
                {
                    var centralDir = Path.GetDirectoryName(centralPath);
                    if (centralDir != null)
                    {
                        var projectDir = Path.GetDirectoryName(centralDir);
                        if (projectDir != null)
                        {
                            string pName = Path.GetFileName(projectDir);
                            if (!string.IsNullOrEmpty(pName) && !pName.Equals("RevitDriveCache", StringComparison.OrdinalIgnoreCase))
                            {
                                return pName;
                            }
                        }
                    }
                }
            }
            catch { }

            if (!string.IsNullOrEmpty(ActiveProjectId))
            {
                string p = ActiveProjectId;
                if (p.EndsWith("_Central", StringComparison.OrdinalIgnoreCase))
                    p = p.Substring(0, p.Length - "_Central".Length);
                return p;
            }

            string name = Path.GetFileNameWithoutExtension(centralPath);
            if (name.EndsWith("_Central", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(0, name.Length - "_Central".Length);
            }
            return name;
        }

        public static string GetCentralModelPath(Document doc)
        {
            try
            {
                var modelPath = doc.GetWorksharingCentralModelPath();
                if (modelPath == null) return string.Empty;
                return ModelPathUtils.ConvertModelPathToUserVisiblePath(modelPath);
            }
            catch
            {
                return string.Empty;
            }
        }

        public static bool IsDriveManagedPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var cfg = AppConfig.Load();
            if (!string.IsNullOrEmpty(cfg.LocalCachePath) &&
                path.IndexOf(cfg.LocalCachePath, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return path.IndexOf("RevitDriveCache", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
