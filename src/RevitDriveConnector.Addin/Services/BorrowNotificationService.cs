using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitDriveConnector.Addin.UI;
using RevitDriveConnector.Core.IPC;
using RevitDriveConnector.Core.Models;

namespace RevitDriveConnector.Addin.Services
{
    public class BorrowGrantExternalHandler : IExternalEventHandler
    {
        private static readonly NamedPipeIpcClient IpcClient = new();
        public ConcurrentQueue<BorrowRequest> PendingGrants { get; } = new();

        public void Execute(UIApplication app)
        {
            var doc = app.ActiveUIDocument?.Document;
            if (doc == null || !doc.IsWorkshared) return;

            string username = doc.Application.Username;
            var batch = new List<BorrowRequest>();
            while (PendingGrants.TryDequeue(out var item))
            {
                batch.Add(item);
            }
            if (batch.Count == 0) return;

            var grantedBatch = new List<BorrowRequest>();
            var blockedBatch = new List<BorrowRequest>();

            bool ok = SynchronizationCoordinator.ExecuteLockedCentralOperation(doc, () =>
            {
                var relOptions = new RelinquishOptions(false)
                {
                    CheckedOutElements = true,
                    StandardWorksets = false,
                    ViewWorksets = false,
                    FamilyWorksets = false,
                    UserWorksets = true
                };
                WorksharingUtils.RelinquishOwnership(doc, relOptions, new TransactWithCentralOptions());

                foreach (var req in batch)
                {
                    var elemId = new ElementId(req.ElementId);
                    if (doc.GetElement(elemId) != null &&
                        WorksharingUtils.GetCheckoutStatus(doc, elemId, out _) == CheckoutStatus.OwnedByCurrentUser)
                    {
                        blockedBatch.Add(req);
                    }
                    else
                    {
                        grantedBatch.Add(req);
                    }
                }

                return grantedBatch.Count > 0;
            }, out string err);

            if (!ok)
            {
                System.Windows.MessageBox.Show(
                    $"Impossibile concedere e caricare il rilascio su Google Drive in sicurezza:\n{err}\n\nRiprova dal Centro Prestiti o sincronizza prima il modello.",
                    "Drive Connector - Concessione Prestito",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            if (blockedBatch.Count > 0)
            {
                System.Windows.MessageBox.Show(
                    "Uno o più elementi richiesti contengono modifiche locali non ancora sincronizzate e non possono essere rilasciati automaticamente.\n\n" +
                    "Esegui prima 'Sincronizza Drive' per pubblicare le tue modifiche e liberare gli elementi.",
                    "Drive Connector - Sincronizzazione Richiesta",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
            }

            foreach (var req in grantedBatch)
            {
                try
                {
                    var respTask = Task.Run(() => IpcClient.SendRequestAsync(new IpcRequest
                    {
                        Command = IpcCommand.RespondToBorrowRequest,
                        PayloadJson = JsonSerializer.Serialize(new
                        {
                            ProjectId = req.ProjectId,
                            RequestId = req.RequestId,
                            Status = "Granted",
                            User = username
                        })
                    }, timeoutMs: 10000));
                    respTask.Wait();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BorrowGrantExternalHandler] Error responding to borrow: {ex.Message}");
                }
            }
        }

        public string GetName() => "RevitDriveConnector_BorrowGrantHandler";
    }

    public static class BorrowNotificationService
    {
        private static readonly NamedPipeIpcClient IpcClient = new();
        private static readonly HashSet<string> NotifiedRequestIds = new();
        private static readonly List<BorrowToastWindow> ActiveToasts = new();
        private static readonly object SyncLock = new();

        private static BorrowGrantExternalHandler? _grantHandler;
        private static ExternalEvent? _grantExternalEvent;

        public static void InitializeExternalEvent()
        {
            if (_grantExternalEvent == null)
            {
                _grantHandler = new BorrowGrantExternalHandler();
                _grantExternalEvent = ExternalEvent.Create(_grantHandler);
            }
        }

        public static void QueueGrantAndRelinquish(BorrowRequest request)
        {
            if (_grantHandler != null && _grantExternalEvent != null)
            {
                _grantHandler.PendingGrants.Enqueue(request);
                _grantExternalEvent.Raise();
            }
        }

        public static bool RelinquishAndGrantImmediate(Document doc, BorrowRequest request, string username, out string errorMessage)
        {
            bool stillOwnedByCurrentUser = false;
            bool ok = SynchronizationCoordinator.ExecuteLockedCentralOperation(doc, () =>
            {
                var relOptions = new RelinquishOptions(false)
                {
                    CheckedOutElements = true,
                    StandardWorksets = false,
                    ViewWorksets = false,
                    FamilyWorksets = false,
                    UserWorksets = true
                };
                WorksharingUtils.RelinquishOwnership(doc, relOptions, new TransactWithCentralOptions());

                var elemId = new ElementId(request.ElementId);
                if (doc.GetElement(elemId) != null &&
                    WorksharingUtils.GetCheckoutStatus(doc, elemId, out _) == CheckoutStatus.OwnedByCurrentUser)
                {
                    stillOwnedByCurrentUser = true;
                    return false;
                }
                return true;
            }, out errorMessage);

            if (ok && stillOwnedByCurrentUser)
            {
                errorMessage = "L'elemento contiene modifiche locali non ancora sincronizzate. Esegui prima 'Sincronizza Drive' per poterlo rilasciare.";
                return false;
            }
            return ok;
        }

        public static void OnIdlingCheck(UIApplication uiapp)
        {
            // Unified .connector polling is now handled by LiveElementLockService's background poller
            // (1 single Google Drive API call for Live Locks + Borrow Requests + Sync Lock).
        }

        public static void ProcessPolledRequests(
            string username,
            List<BorrowRequest>? pendingIncoming,
            List<BorrowRequest>? outgoing)
        {
            if (pendingIncoming != null)
            {
                foreach (var req in pendingIncoming)
                {
                    bool shouldNotify = false;
                    lock (SyncLock)
                    {
                        if (!NotifiedRequestIds.Contains(req.RequestId))
                        {
                            NotifiedRequestIds.Add(req.RequestId);
                            shouldNotify = true;
                        }
                    }

                    if (shouldNotify)
                    {
                        App.UiDispatcher?.BeginInvoke(new Action(() =>
                        {
                            ShowToast(req, username, isInformational: false);
                        }));
                    }
                }
            }

            if (outgoing != null)
            {
                foreach (var req in outgoing)
                {
                    if (req.Status == BorrowRequestStatus.Pending) continue;

                    string notifyKey = $"{req.RequestId}_{req.Status}";
                    bool shouldNotify = false;

                    lock (SyncLock)
                    {
                        if (!NotifiedRequestIds.Contains(notifyKey))
                        {
                            NotifiedRequestIds.Add(notifyKey);
                            if (req.RespondedAtUtc.HasValue && (DateTime.UtcNow - req.RespondedAtUtc.Value).TotalMinutes < 20)
                            {
                                shouldNotify = true;
                            }
                        }
                    }

                    if (shouldNotify)
                    {
                        App.UiDispatcher?.BeginInvoke(new Action(() =>
                        {
                            ShowToast(req, username, isInformational: true);
                        }));
                    }
                }
            }
        }

        private static void ShowToast(BorrowRequest req, string username, bool isInformational)
        {
            try
            {
                int stackIndex = 0;
                lock (SyncLock)
                {
                    stackIndex = ActiveToasts.Count;
                }

                var toast = new BorrowToastWindow(req, username, stackIndex, isInformational);
                toast.ToastClosed += (s, e) =>
                {
                    lock (SyncLock)
                    {
                        ActiveToasts.Remove(toast);
                    }
                };

                lock (SyncLock)
                {
                    ActiveToasts.Add(toast);
                }

                toast.Show();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BorrowNotificationService] Errore visualizzazione toast: {ex.Message}");
            }
        }

        public static void ClearSession()
        {
            lock (SyncLock)
            {
                NotifiedRequestIds.Clear();
                foreach (var toast in ActiveToasts.ToArray())
                {
                    try { toast.Close(); } catch { }
                }
                ActiveToasts.Clear();
            }
        }
    }
}
