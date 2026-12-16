using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using RevitDriveConnector.Core.Models;
using RevitDriveConnector.Core.Utils;

namespace RevitDriveConnector.Addin.Services
{
    public sealed class LocalLineageSidecar
    {
        [JsonPropertyName("centralEpochId")]
        public string? CentralEpochId { get; set; }

        [JsonPropertyName("lastCentralEpisodeVersion")]
        public int LastCentralEpisodeVersion { get; set; }

        [JsonPropertyName("lastCentralEpisodeGuid")]
        public string? LastCentralEpisodeGuid { get; set; }

        [JsonPropertyName("updatedUtc")]
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class LocalCompatibilityResult
    {
        public bool IsCompatible { get; set; }
        public bool HasUnsavedLocalChanges { get; set; }
        public string Reason { get; set; } = string.Empty;
        public int LocalEpisodeVersion { get; set; }
        public Guid LocalEpisodeGuid { get; set; }
        public int CentralEpisodeVersion { get; set; }
        public Guid CentralEpisodeGuid { get; set; }
        public string? ManifestEpochId { get; set; }
    }

    /// <summary>
    /// Enforces deterministic Revit Worksharing compatibility between local models and the Central cache.
    /// Prevents "Modello centrale incompatibile" before opening, reloading, or synchronizing,
    /// and rescues any unsaved local changes to Desktop before recreating a fresh local copy.
    /// </summary>
    public static class WorksharingCompatibilityService
    {
        public static string GetSidecarPath(string localFilePath) => localFilePath + ".lineage.json";

        public static LocalLineageSidecar? ReadLocalLineageSidecar(string localFilePath)
        {
            try
            {
                string path = GetSidecarPath(localFilePath);
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<LocalLineageSidecar>(File.ReadAllText(path));
            }
            catch
            {
                return null;
            }
        }

        public static void WriteLocalLineageSidecar(string localFilePath, string centralFilePath, string projectDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(centralFilePath)) return;

                var centralInfo = BasicFileInfo.Extract(centralFilePath);
                var manifest = ReadLocalManifest(projectDir);

                var sidecar = new LocalLineageSidecar
                {
                    CentralEpochId = manifest?.CentralEpochId,
                    LastCentralEpisodeVersion = centralInfo.LatestCentralVersion,
                    LastCentralEpisodeGuid = centralInfo.LatestCentralEpisodeGUID.ToString("D"),
                    UpdatedUtc = DateTime.UtcNow
                };

                string path = GetSidecarPath(localFilePath);
                string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
                File.WriteAllText(tmp, JsonSerializer.Serialize(sidecar, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, path, true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("WorksharingCompatibilityService", $"Impossibile salvare sidecar lineage per '{localFilePath}'", ex);
            }
        }

        public static string ResolveActiveLocalFilePath(
            string localDir,
            string projectName,
            string username,
            HashSet<string>? openDocPaths = null)
        {
            string canonical = Path.Combine(localDir, $"{projectName}_{username}.rvt");
            if (!Directory.Exists(localDir)) return canonical;

            var candidates = new List<string>();
            if (File.Exists(canonical)) candidates.Add(canonical);

            try
            {
                foreach (var f in Directory.GetFiles(localDir, $"{projectName}_{username}_*.rvt"))
                {
                    if (!candidates.Contains(f, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(f);
                    }
                }
            }
            catch { }

            if (candidates.Count == 0) return canonical;

            if (openDocPaths != null)
            {
                foreach (var c in candidates)
                {
                    try
                    {
                        if (openDocPaths.Contains(Path.GetFullPath(c))) return c;
                    }
                    catch { }
                }
            }

            return candidates
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .First();
        }

        public static LocalCompatibilityResult InspectLocalCompatibility(
            string localFilePath,
            string centralFilePath,
            string projectDir,
            int? overrideLocalEpVer = null,
            Guid? overrideLocalEpGuid = null,
            string? overrideLocalEpochId = null)
        {
            var res = new LocalCompatibilityResult();

            if (!File.Exists(centralFilePath))
            {
                res.IsCompatible = false;
                res.Reason = "Modello centrale non trovato nella cache locale.";
                return res;
            }

            if (!File.Exists(localFilePath))
            {
                res.IsCompatible = false;
                res.Reason = "File locale non presente.";
                return res;
            }

            try
            {
                var localInfo = BasicFileInfo.Extract(localFilePath);
                var centralInfo = BasicFileInfo.Extract(centralFilePath);

                res.HasUnsavedLocalChanges = !localInfo.AllLocalChangesSavedToCentral;

                if (!localInfo.IsWorkshared || !centralInfo.IsWorkshared)
                {
                    res.IsCompatible = false;
                    res.Reason = "Uno dei file non ha il worksharing abilitato.";
                    return res;
                }

                if (!string.IsNullOrWhiteSpace(localInfo.Format) &&
                    !string.IsNullOrWhiteSpace(centralInfo.Format) &&
                    !string.Equals(localInfo.Format, centralInfo.Format, StringComparison.OrdinalIgnoreCase))
                {
                    res.IsCompatible = false;
                    res.Reason = $"Versione Revit incompatibile (locale: {localInfo.Format}, centrale: {centralInfo.Format}).";
                    return res;
                }

                int localEpVer = overrideLocalEpVer ?? localInfo.LatestCentralVersion;
                Guid localEpGuid = overrideLocalEpGuid ?? localInfo.LatestCentralEpisodeGUID;
                int centralEpVer = centralInfo.LatestCentralVersion;
                Guid centralEpGuid = centralInfo.LatestCentralEpisodeGUID;

                var manifest = ReadLocalManifest(projectDir);
                var sidecar = ReadLocalLineageSidecar(localFilePath);
                string? localEpoch = overrideLocalEpochId ?? sidecar?.CentralEpochId;
                string? manifestEpoch = manifest?.CentralEpochId;

                res.LocalEpisodeVersion = localEpVer;
                res.LocalEpisodeGuid = localEpGuid;
                res.CentralEpisodeVersion = centralEpVer;
                res.CentralEpisodeGuid = centralEpGuid;
                res.ManifestEpochId = manifestEpoch;

                string centralDir = Path.GetDirectoryName(centralFilePath)!;
                string? backupDir = RevitBackupInspector.FindCentralBackupDir(centralDir, Path.GetFileName(projectDir));
                var backupEpisodes = RevitBackupInspector.ExtractEpisodesFromBackupDir(backupDir);

                var (ok, reason) = RevitBackupInspector.VerifyEpisodeCompatibility(
                    localEpVer,
                    localEpGuid,
                    localInfo.CentralPath,
                    centralFilePath,
                    centralEpVer,
                    centralEpGuid,
                    backupEpisodes,
                    manifest?.EpisodeHistory,
                    localEpoch,
                    manifestEpoch);

                res.IsCompatible = ok;
                res.Reason = reason;
                return res;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("WorksharingCompatibilityService", $"InspectLocalCompatibility fallito su '{localFilePath}'", ex);
                res.IsCompatible = false;
                res.Reason = $"Impossibile verificare la compatibilità del file locale: {ex.Message}";
                return res;
            }
        }

        public static string CreateOrReplaceCompatibleLocal(
            string centralFilePath,
            string localDir,
            string projectName,
            string username,
            string projectDir,
            HashSet<string>? openDocPaths,
            out string? rescuedDesktopCopyPath)
        {
            rescuedDesktopCopyPath = null;
            Directory.CreateDirectory(localDir);

            // Find all existing local copies for this user that are NOT open in Revit
            var existingLocals = new List<string>();
            string canonicalPath = Path.Combine(localDir, $"{projectName}_{username}.rvt");
            if (File.Exists(canonicalPath)) existingLocals.Add(canonicalPath);
            try
            {
                foreach (var f in Directory.GetFiles(localDir, $"{projectName}_{username}_*.rvt"))
                {
                    if (!existingLocals.Contains(f, StringComparer.OrdinalIgnoreCase))
                        existingLocals.Add(f);
                }
            }
            catch { }

            var closedLocals = existingLocals
                .Where(f => openDocPaths == null || !openDocPaths.Contains(SafeFullPath(f)))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();

            // Rescue unsaved local changes from the newest closed local copy before deleting it
            if (closedLocals.Count > 0)
            {
                string newest = closedLocals[0];
                try
                {
                    var info = BasicFileInfo.Extract(newest);
                    if (!info.AllLocalChangesSavedToCentral)
                    {
                        rescuedDesktopCopyPath = CopyFileToDesktopRescue(newest, projectName, username);
                    }
                }
                catch { }
            }

            foreach (var staleFile in closedLocals)
            {
                string baseName = Path.GetFileNameWithoutExtension(staleFile);
                string staleBackup = Path.Combine(localDir, baseName + "_backup");
                SafeDeleteFileAndDirectory(staleFile, staleBackup);
                SafeDeleteFileAndDirectory(GetSidecarPath(staleFile), string.Empty);
            }

            string targetLocalPath = canonicalPath;
            string targetBackupDir = Path.Combine(localDir, $"{projectName}_{username}_backup");
            int suffix = 1;
            while (File.Exists(targetLocalPath) || Directory.Exists(targetBackupDir))
            {
                targetLocalPath = Path.Combine(localDir, $"{projectName}_{username}_{suffix}.rvt");
                targetBackupDir = Path.Combine(localDir, $"{projectName}_{username}_{suffix}_backup");
                suffix++;
            }

            var centralModelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(centralFilePath);
            var localModelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(targetLocalPath);

            WorksharingUtils.CreateNewLocal(centralModelPath, localModelPath);
            WriteLocalLineageSidecar(targetLocalPath, centralFilePath, projectDir);

            return targetLocalPath;
        }

        public static string? RescueOpenDocumentToDesktop(Document doc, string projectName, string username)
        {
            if (doc == null || string.IsNullOrWhiteSpace(doc.PathName) || !File.Exists(doc.PathName))
            {
                return null;
            }
            return CopyFileToDesktopRescue(doc.PathName, projectName, username);
        }

        private static string? CopyFileToDesktopRescue(string sourceRvtPath, string projectName, string username)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop)) return null;

                string safeProj = string.Join("_", projectName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
                string safeUser = string.Join("_", username.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
                string destPath = Path.Combine(desktop, $"{safeProj}_RecuperoModifiche_{safeUser}_{DateTime.Now:yyyyMMdd_HHmmss}.rvt");

                using (var src = new FileStream(sourceRvtPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    src.CopyTo(dst);
                }

                AppLogger.Info("WorksharingCompatibilityService", $"Copia di sicurezza salvata sul Desktop: '{destPath}'.");
                return destPath;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("WorksharingCompatibilityService", $"Impossibile salvare copia di sicurezza da '{sourceRvtPath}'", ex);
                return null;
            }
        }

        public static ProjectManifest? ReadLocalManifest(string projectDir)
        {
            try
            {
                string mfPath = Path.Combine(projectDir, "manifest.json");
                if (!File.Exists(mfPath)) return null;
                return JsonSerializer.Deserialize<ProjectManifest>(File.ReadAllText(mfPath));
            }
            catch
            {
                return null;
            }
        }

        private static string SafeFullPath(string path)
        {
            try { return Path.GetFullPath(path); } catch { return path; }
        }

        public static void SafeDeleteFileAndDirectory(string filePath, string dirPath)
        {
            try
            {
                if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                {
                    File.SetAttributes(filePath, FileAttributes.Normal);
                    File.Delete(filePath);
                }
            }
            catch { }

            try
            {
                if (!string.IsNullOrEmpty(dirPath) && Directory.Exists(dirPath))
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
