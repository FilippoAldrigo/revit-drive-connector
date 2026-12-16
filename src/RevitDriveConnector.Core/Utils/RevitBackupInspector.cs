using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RevitDriveConnector.Core.Utils
{
    /// <summary>
    /// Extracts Revit Worksharing Episode (version + GUID) history directly from
    /// *_backup/basicfileinfo.*.dat binary files and verifies whether a local copy
    /// shares an unbroken ancestry with the Central model.
    /// </summary>
    public static class RevitBackupInspector
    {
        private const string SentinelGuid = "face0000-1223-3344-4455-555666666333";

        /// <summary>
        /// Reads all basicfileinfo.*.dat files in <paramref name="backupDir"/> and maps
        /// each Episode Version to its Episode GUID.
        /// </summary>
        public static Dictionary<int, Guid> ExtractEpisodesFromBackupDir(string? backupDir)
        {
            var result = new Dictionary<int, Guid>();
            if (string.IsNullOrWhiteSpace(backupDir) || !Directory.Exists(backupDir))
            {
                return result;
            }

            try
            {
                var files = Directory.GetFiles(backupDir, "basicfileinfo.*.dat")
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

                foreach (var file in files)
                {
                    try
                    {
                        byte[] bytes;
                        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            bytes = new byte[fs.Length];
                            int totalRead = 0;
                            while (totalRead < bytes.Length)
                            {
                                int read = fs.Read(bytes, totalRead, bytes.Length - totalRead);
                                if (read == 0) break;
                                totalRead += read;
                            }
                        }

                        if (TryParseEpisodeFromBasicFileInfoBytes(bytes, out int ver, out Guid guid))
                        {
                            result[ver] = guid;
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("RevitBackupInspector", $"Impossibile leggere gli episodi da '{backupDir}'", ex);
            }

            return result;
        }

        /// <summary>
        /// Parses the binary basicfileinfo.*.dat structure to extract (EpisodeVersion, EpisodeGuid).
        /// Revit stores UTF-16LE GUID strings prefixed by Int32(36) and immediately preceded by Int32 version.
        /// </summary>
        public static bool TryParseEpisodeFromBasicFileInfoBytes(byte[]? bytes, out int episodeVersion, out Guid episodeGuid)
        {
            episodeVersion = 0;
            episodeGuid = Guid.Empty;
            if (bytes == null || bytes.Length < 80) return false;

            for (int i = 4; i <= bytes.Length - 76; i++)
            {
                if (BitConverter.ToInt32(bytes, i) == 36)
                {
                    string candidate = Encoding.Unicode.GetString(bytes, i + 4, 72);
                    if (!string.Equals(candidate, SentinelGuid, StringComparison.OrdinalIgnoreCase) &&
                        Guid.TryParse(candidate, out Guid parsedGuid) &&
                        parsedGuid != Guid.Empty)
                    {
                        int candidateVer = BitConverter.ToInt32(bytes, i - 4);
                        if (candidateVer > 0 && candidateVer < 10_000_000)
                        {
                            episodeVersion = candidateVer;
                            episodeGuid = parsedGuid;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Finds the *_Central_backup folder inside <paramref name="centralDir"/> and returns
        /// the highest episode (LatestVersion, LatestGuid) recorded there.
        /// </summary>
        public static (int LatestVersion, Guid LatestGuid)? ExtractLatestEpisodeFromCentralDir(string? centralDir, string? projectName = null)
        {
            string? backupDir = FindCentralBackupDir(centralDir, projectName);
            if (string.IsNullOrEmpty(backupDir)) return null;

            var episodes = ExtractEpisodesFromBackupDir(backupDir);
            if (episodes.Count == 0) return null;

            var latest = episodes.OrderByDescending(kv => kv.Key).First();
            return (latest.Key, latest.Value);
        }

        public static string? FindCentralBackupDir(string? centralDir, string? projectName = null)
        {
            if (string.IsNullOrWhiteSpace(centralDir) || !Directory.Exists(centralDir)) return null;

            if (!string.IsNullOrWhiteSpace(projectName))
            {
                string expected = Path.Combine(centralDir, $"{projectName}_Central_backup");
                if (Directory.Exists(expected)) return expected;
            }

            var centralBackupDirs = Directory.GetDirectories(centralDir, "*_Central_backup");
            if (centralBackupDirs.Length > 0)
            {
                return centralBackupDirs.OrderByDescending(Directory.GetLastWriteTimeUtc).First();
            }

            var anyBackupDirs = Directory.GetDirectories(centralDir, "*_backup");
            if (anyBackupDirs.Length > 0)
            {
                return anyBackupDirs.OrderByDescending(Directory.GetLastWriteTimeUtc).First();
            }

            return null;
        }

        /// <summary>
        /// Checks whether a local workshared Revit model is compatible with the current Central model
        /// (same path, same epoch, unbroken episode ancestry).
        /// </summary>
        public static (bool IsCompatible, string Reason) VerifyEpisodeCompatibility(
            int localEpisodeVer,
            Guid localEpisodeGuid,
            string? localCentralPath,
            string? expectedCentralPath,
            int centralEpisodeVer,
            Guid centralEpisodeGuid,
            IReadOnlyDictionary<int, Guid>? centralBackupEpisodes,
            IReadOnlyDictionary<int, string>? manifestEpisodeHistory,
            string? localEpochId = null,
            string? manifestEpochId = null)
        {
            if (!string.IsNullOrWhiteSpace(localCentralPath) && !string.IsNullOrWhiteSpace(expectedCentralPath))
            {
                if (!string.Equals(NormalizePath(localCentralPath), NormalizePath(expectedCentralPath), StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "Il percorso del modello centrale registrato nel file locale non corrisponde.");
                }
            }

            if (!string.IsNullOrWhiteSpace(localEpochId) && !string.IsNullOrWhiteSpace(manifestEpochId))
            {
                if (!string.Equals(localEpochId.Trim(), manifestEpochId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "Il modello centrale è stato rigenerato o ripristinato a una versione precedente (nuova epoca).");
                }
            }

            if (centralEpisodeVer > 0 && localEpisodeVer > centralEpisodeVer)
            {
                return (false, $"La copia locale ha un episodio ({localEpisodeVer}) successivo al modello centrale ({centralEpisodeVer}).");
            }

            if (centralEpisodeVer > 0 &&
                localEpisodeVer == centralEpisodeVer &&
                localEpisodeGuid != Guid.Empty &&
                centralEpisodeGuid != Guid.Empty &&
                localEpisodeGuid != centralEpisodeGuid)
            {
                return (false, $"Conflitto di episodio ({localEpisodeVer}): la copia locale appartiene a una sincronizzazione non pubblicata divergente dal centrale.");
            }

            if (localEpisodeVer > 0 && localEpisodeGuid != Guid.Empty)
            {
                if (centralBackupEpisodes != null &&
                    centralBackupEpisodes.TryGetValue(localEpisodeVer, out Guid bkGuid) &&
                    bkGuid != Guid.Empty &&
                    bkGuid != localEpisodeGuid)
                {
                    return (false, $"L'episodio base ({localEpisodeVer}) della copia locale non corrisponde alla cronologia del modello centrale.");
                }

                if (manifestEpisodeHistory != null &&
                    manifestEpisodeHistory.TryGetValue(localEpisodeVer, out string? mfGuidStr) &&
                    Guid.TryParse(mfGuidStr, out Guid mfGuid) &&
                    mfGuid != Guid.Empty &&
                    mfGuid != localEpisodeGuid)
                {
                    return (false, $"L'episodio base ({localEpisodeVer}) della copia locale non corrisponde allo storico cloud del progetto.");
                }
            }

            return (true, "Compatibile");
        }

        private static string NormalizePath(string path)
        {
            try
            {
                return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                    .TrimEnd(Path.DirectorySeparatorChar);
            }
        }
    }
}
