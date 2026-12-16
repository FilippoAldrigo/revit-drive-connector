using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitDriveConnector.Core.Models;
using RevitDriveConnector.Core.Services;
using RevitDriveConnector.Core.Services.Drive;
using RevitDriveConnector.Core.Utils;
using Xunit;

namespace RevitDriveConnector.Tests
{
    public class WorksharingCompatibilityAndAtomicityTests
    {
        private static (GoogleDriveService Service, string CacheRoot) CreateTestService(FakeDriveHttpHandler fakeDrive)
        {
            string cacheRoot = Path.Combine(Path.GetTempPath(), "RdcTestAtom_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(cacheRoot);
            var cfg = new AppConfig
            {
                LocalCachePath = cacheRoot,
                SyncTimeoutSeconds = 120,
                EnableLiveElementLocks = true,
                UploadChunkSizeMb = 1
            };
            var svc = new GoogleDriveService(cfg, fakeDrive, _ => Task.FromResult("mock-token"), customAppDataDir: cacheRoot);
            return (svc, cacheRoot);
        }

        private static byte[] BuildSyntheticBasicFileInfoBytes(int episodeVersion, Guid episodeGuid)
        {
            // Mimics Revit's basicfileinfo.*.dat binary layout:
            // header padding + sentinel GUID + Int32 episodeVersion + Int32(36) + UTF-16LE GUID
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.Unicode, leaveOpen: true);

            bw.Write(new byte[] { 0x0e, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00 });
            bw.Write(36);
            bw.Write(Encoding.Unicode.GetBytes("face0000-1223-3344-4455-555666666333"));
            bw.Write((byte)0x01);
            bw.Write(episodeVersion);
            bw.Write(36);
            bw.Write(Encoding.Unicode.GetBytes(episodeGuid.ToString("D")));
            bw.Write(new byte[32]);
            bw.Flush();
            return ms.ToArray();
        }

        [Fact]
        public void RevitBackupInspector_ExtractsEpisodesAndDetectsForkRollbackAndValidAncestry()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RdcTestBfi_" + Guid.NewGuid().ToString("N"));
            string backupDir = Path.Combine(tempDir, "Hospital_Central_backup");
            Directory.CreateDirectory(backupDir);

            try
            {
                Guid ep1 = Guid.NewGuid();
                Guid ep2 = Guid.NewGuid();
                Guid ep3 = Guid.NewGuid();
                Guid forkGuid = Guid.NewGuid();

                File.WriteAllBytes(Path.Combine(backupDir, "basicfileinfo.0001.dat"), BuildSyntheticBasicFileInfoBytes(1, ep1));
                File.WriteAllBytes(Path.Combine(backupDir, "basicfileinfo.0002.dat"), BuildSyntheticBasicFileInfoBytes(2, ep2));
                File.WriteAllBytes(Path.Combine(backupDir, "basicfileinfo.0003.dat"), BuildSyntheticBasicFileInfoBytes(3, ep3));

                var extracted = RevitBackupInspector.ExtractEpisodesFromBackupDir(backupDir);
                Assert.Equal(3, extracted.Count);
                Assert.Equal(ep1, extracted[1]);
                Assert.Equal(ep2, extracted[2]);
                Assert.Equal(ep3, extracted[3]);

                var latest = RevitBackupInspector.ExtractLatestEpisodeFromCentralDir(tempDir, "Hospital");
                Assert.NotNull(latest);
                Assert.Equal(3, latest!.Value.LatestVersion);
                Assert.Equal(ep3, latest.Value.LatestGuid);

                string centralPath = @"C:\RevitDriveCache\Hospital\Central\Hospital_Central.rvt";

                // 1. Valid ancestor local (created at episode 1 while central advanced to episode 3)
                var validRes = RevitBackupInspector.VerifyEpisodeCompatibility(
                    1, ep1, centralPath, centralPath,
                    3, ep3, extracted, null, "epoch-A", "epoch-A");
                Assert.True(validRes.IsCompatible);

                // 2. Divergent fork at episode 2 -> MUST reject
                var forkRes = RevitBackupInspector.VerifyEpisodeCompatibility(
                    2, forkGuid, centralPath, centralPath,
                    3, ep3, extracted, null, "epoch-A", "epoch-A");
                Assert.False(forkRes.IsCompatible);

                // 3. Local ahead of Central (e.g. post-rollback) -> MUST reject
                var aheadRes = RevitBackupInspector.VerifyEpisodeCompatibility(
                    4, Guid.NewGuid(), centralPath, centralPath,
                    3, ep3, extracted, null, "epoch-A", "epoch-A");
                Assert.False(aheadRes.IsCompatible);

                // 4. Epoch mismatch (Central was re-created/rolled back) -> MUST reject
                var epochRes = RevitBackupInspector.VerifyEpisodeCompatibility(
                    1, ep1, centralPath, centralPath,
                    3, ep3, extracted, null, "epoch-A", "epoch-B");
                Assert.False(epochRes.IsCompatible);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task AtomicUpload_DoesNotCorruptLocalManifestOrDeleteOldCloudBackupFilesWhenUploadFailsMidway()
        {
            var fakeDrive = new FakeDriveHttpHandler();
            var (svc, cacheRoot) = CreateTestService(fakeDrive);

            try
            {
                string projDir = Path.Combine(cacheRoot, "AtomicProj");
                string centralDir = Path.Combine(projDir, "Central");
                string backupDir = Path.Combine(centralDir, "AtomicProj_Central_backup");
                Directory.CreateDirectory(backupDir);

                string centralRvt = Path.Combine(centralDir, "AtomicProj_Central.rvt");
                string inc1 = Path.Combine(backupDir, "incrementtable.0001.dat");
                await File.WriteAllTextAsync(centralRvt, "RVT_V1");
                await File.WriteAllTextAsync(inc1, "INC_1");

                await svc.CreateCloudProjectAsync("AtomicProj", centralRvt, "Filippo");

                string localManifestPath = Path.Combine(projDir, "manifest.json");
                var localManifestV1 = JsonSerializer.Deserialize<ProjectManifest>(await File.ReadAllTextAsync(localManifestPath));
                Assert.NotNull(localManifestV1);
                Assert.Equal(1, localManifestV1!.Version);

                // Prepare v2 locally (replace incrementtable.0001.dat with 0002.dat and update .rvt)
                File.Delete(inc1);
                await File.WriteAllTextAsync(Path.Combine(backupDir, "incrementtable.0002.dat"), "INC_2");
                await File.WriteAllTextAsync(centralRvt, "RVT_V2_MODIFIED");

                // Simulate failure right when updating AtomicProj_Central.rvt
                fakeDrive.FailUploadForFileName = "AtomicProj_Central.rvt";
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    svc.UploadProjectChangesAsync("AtomicProj", centralRvt, "Filippo", expectedBaseVersion: 1));

                // Local manifest MUST remain v1 (not prematurely bumped to v2!)
                var localManifestAfterFail = JsonSerializer.Deserialize<ProjectManifest>(await File.ReadAllTextAsync(localManifestPath));
                Assert.Equal(1, localManifestAfterFail!.Version);

                // Cloud manifest MUST remain v1 and old cloud incrementtable.0001.dat MUST NOT have been deleted before commit!
                var cloudMfFile = fakeDrive.GetAllFiles().Single(f => f.Name == "manifest.json" && !f.Trashed);
                var cloudManifest = JsonSerializer.Deserialize<ProjectManifest>(Encoding.UTF8.GetString(cloudMfFile.Content));
                Assert.Equal(1, cloudManifest!.Version);
                Assert.Contains(fakeDrive.GetAllFiles(), f => f.Name == "incrementtable.0001.dat" && !f.Trashed);

                // Recover network -> retry upload -> MUST advance cleanly to v2 (not v3!) and now delete 0001.dat
                fakeDrive.FailUploadForFileName = null;
                await svc.UploadProjectChangesAsync("AtomicProj", centralRvt, "Filippo", expectedBaseVersion: 1);

                var localManifestV2 = JsonSerializer.Deserialize<ProjectManifest>(await File.ReadAllTextAsync(localManifestPath));
                Assert.Equal(2, localManifestV2!.Version);
                var cloudManifestV2 = JsonSerializer.Deserialize<ProjectManifest>(Encoding.UTF8.GetString(
                    fakeDrive.GetAllFiles().Single(f => f.Name == "manifest.json" && !f.Trashed).Content));
                Assert.Equal(2, cloudManifestV2!.Version);
                Assert.DoesNotContain(fakeDrive.GetAllFiles(), f => f.Name == "incrementtable.0001.dat" && !f.Trashed);
                Assert.Contains(fakeDrive.GetAllFiles(), f => f.Name == "incrementtable.0002.dat" && !f.Trashed);
            }
            finally
            {
                if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, true);
            }
        }

        [Fact]
        public async Task UploadWithFencing_KeepsDistributedLockAliveForRetryAndPreventsSplitBrain()
        {
            var fakeDrive = new FakeDriveHttpHandler();
            var (svcA, cacheA) = CreateTestService(fakeDrive);
            var (svcB, cacheB) = CreateTestService(fakeDrive);

            try
            {
                string projDirA = Path.Combine(cacheA, "FencedBIM");
                string centralA = Path.Combine(projDirA, "Central", "FencedBIM_Central.rvt");
                Directory.CreateDirectory(Path.GetDirectoryName(centralA)!);
                await File.WriteAllTextAsync(centralA, "V1");
                await svcA.CreateCloudProjectAsync("FencedBIM", centralA, "Filippo");

                // Filippo acquires lock and tries to upload v2, which fails mid-way
                var lockA = await svcA.AcquireProjectLockAsync(new LockRequest { ProjectId = "FencedBIM", User = "Filippo", Machine = "PC-A", TimeoutSeconds = 180 });
                Assert.Equal(SyncLockStatus.LockAcquired, lockA.Status);

                await File.WriteAllTextAsync(centralA, "V2_ByFilippo");
                fakeDrive.FailUploadForFileName = "FencedBIM_Central.rvt";
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    svcA.UploadProjectChangesAsync("FencedBIM", centralA, "Filippo", expectedBaseVersion: 1, activeLockToken: lockA.LockToken));

                // Because ReleaseLockOnFailure=false keeps Filippo's lock alive, Francesco MUST still be denied!
                var lockB = await svcB.AcquireProjectLockAsync(new LockRequest { ProjectId = "FencedBIM", User = "Francesco", Machine = "PC-B", TimeoutSeconds = 180 });
                Assert.Equal(SyncLockStatus.LockDeniedBusy, lockB.Status);

                // Filippo retries with the SAME lock token after network recovery -> succeeds!
                fakeDrive.FailUploadForFileName = null;
                await svcA.UploadProjectChangesAsync("FencedBIM", centralA, "Filippo", expectedBaseVersion: 1, activeLockToken: lockA.LockToken);
                Assert.True(await svcA.ReleaseProjectLockAsync("FencedBIM", lockA.LockToken!, "Filippo"));

                // Now Francesco can acquire the lock
                var lockBAfter = await svcB.AcquireProjectLockAsync(new LockRequest { ProjectId = "FencedBIM", User = "Francesco", Machine = "PC-B", TimeoutSeconds = 180 });
                Assert.Equal(SyncLockStatus.LockAcquired, lockBAfter.Status);
            }
            finally
            {
                if (Directory.Exists(cacheA)) Directory.Delete(cacheA, true);
                if (Directory.Exists(cacheB)) Directory.Delete(cacheB, true);
            }
        }

        [Fact]
        public async Task CentralStateHash_DetectsSameSizeRvtContentModification()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RdcTestStateHash_" + Guid.NewGuid().ToString("N"));
            string centralDir = Path.Combine(tempDir, "Central");
            string backupDir = Path.Combine(centralDir, "SameSize_Central_backup");
            Directory.CreateDirectory(backupDir);

            try
            {
                string rvtPath = Path.Combine(centralDir, "SameSize_Central.rvt");
                string rwsPath = Path.Combine(backupDir, "1_1.rws");

                byte[] buf1 = new byte[4096];
                new Random(1).NextBytes(buf1);
                await File.WriteAllBytesAsync(rvtPath, buf1);
                await File.WriteAllBytesAsync(rwsPath, Encoding.UTF8.GetBytes("RWS_UNCHANGED"));

                string hash1 = await CloudProjectSyncService.ComputeCentralStateHashAsync(centralDir, "SameSize", CancellationToken.None);

                // Modify bytes inside .rvt while keeping the EXACT same file length (4096 bytes)
                byte[] buf2 = (byte[])buf1.Clone();
                buf2[1024] ^= 0xFF;
                await File.WriteAllBytesAsync(rvtPath, buf2);
                FileHashCache.InvalidateFile(rvtPath);

                string hash2 = await CloudProjectSyncService.ComputeCentralStateHashAsync(centralDir, "SameSize", CancellationToken.None);

                Assert.NotEqual(hash1, hash2);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private sealed class StubAuthHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public StubAuthHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_responder(request));
        }

        [Fact]
        public async Task AuthValidation_PreservesCredentialsOnTransientNetworkErrorAndClearsOn401()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RdcTestAuth_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 1. Transient DNS / HttpRequestException -> must report IsNetworkError=true and NOT clear auth!
                var offlineHttp = new HttpClient(new StubAuthHttpHandler(_ => throw new HttpRequestException("No such host is known.")));
                var authOffline = new GoogleAuthService(offlineHttp, useFixedConfig: true, customTokenProvider: _ => Task.FromResult("tok"), customAppDataDir: tempDir);
                bool disconnectedFired = false;
                authOffline.OnAccountDisconnected += () => disconnectedFired = true;

                var (acct, isNetErr, _) = await authOffline.ValidateCredentialDetailedAsync();
                Assert.Null(acct);
                Assert.True(isNetErr);
                Assert.False(disconnectedFired);

                // 2. Genuine 401 Unauthorized -> must clear credential and fire OnAccountDisconnected
                var unauthHttp = new HttpClient(new StubAuthHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
                var auth401 = new GoogleAuthService(unauthHttp, useFixedConfig: true, customTokenProvider: _ => Task.FromResult("tok"), customAppDataDir: tempDir);
                bool disconnectedOn401 = false;
                auth401.OnAccountDisconnected += () => disconnectedOn401 = true;

                var (acct401, isNetErr401, _) = await auth401.ValidateCredentialDetailedAsync();
                Assert.Null(acct401);
                Assert.False(isNetErr401);
                Assert.True(disconnectedOn401);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task MixedLegacyManifest_UsesDeterministicEpochIdAndAvoidsFalseEpochMismatch()
        {
            var fakeDrive = new FakeDriveHttpHandler();
            var (svc, cacheRoot) = CreateTestService(fakeDrive);

            try
            {
                string projDir = Path.Combine(cacheRoot, "LegacyEpochProj");
                string centralDir = Path.Combine(projDir, "Central");
                Directory.CreateDirectory(centralDir);
                string centralRvt = Path.Combine(centralDir, "LegacyEpochProj_Central.rvt");
                await File.WriteAllTextAsync(centralRvt, "V1");

                await svc.CreateCloudProjectAsync("LegacyEpochProj", centralRvt, "Filippo");

                static void StripEpoch(string localMfPath, FakeDriveHttpHandler handler)
                {
                    var mfFile = handler.GetAllFiles().Single(f => f.Name == "manifest.json" && !f.Trashed);
                    var cloudMf = JsonSerializer.Deserialize<ProjectManifest>(Encoding.UTF8.GetString(mfFile.Content))!;
                    cloudMf.CentralEpochId = null;
                    mfFile.Content = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cloudMf));

                    var localMf = JsonSerializer.Deserialize<ProjectManifest>(File.ReadAllText(localMfPath))!;
                    localMf.CentralEpochId = null;
                    File.WriteAllText(localMfPath, JsonSerializer.Serialize(localMf));
                }

                string localManifestPath = Path.Combine(projDir, "manifest.json");
                StripEpoch(localManifestPath, fakeDrive);

                await File.WriteAllTextAsync(centralRvt, "V2");
                await svc.UploadProjectChangesAsync("LegacyEpochProj", centralRvt, "Francesco", expectedBaseVersion: 1);
                var mfV2 = JsonSerializer.Deserialize<ProjectManifest>(await File.ReadAllTextAsync(localManifestPath))!;
                Assert.False(string.IsNullOrWhiteSpace(mfV2.CentralEpochId));
                Assert.StartsWith("legacy-", mfV2.CentralEpochId!, StringComparison.Ordinal);

                // Simulate another v1.4.0 teammate overwrite stripping CentralEpochId again
                StripEpoch(localManifestPath, fakeDrive);

                await File.WriteAllTextAsync(centralRvt, "V3");
                await svc.UploadProjectChangesAsync("LegacyEpochProj", centralRvt, "Francesco", expectedBaseVersion: 2);
                var mfV3 = JsonSerializer.Deserialize<ProjectManifest>(await File.ReadAllTextAsync(localManifestPath))!;
                Assert.Equal(mfV2.CentralEpochId, mfV3.CentralEpochId);

                Guid epGuid = Guid.NewGuid();
                var compat = RevitBackupInspector.VerifyEpisodeCompatibility(
                    1, epGuid, centralRvt, centralRvt,
                    1, epGuid, null, null, mfV2.CentralEpochId, mfV3.CentralEpochId);
                Assert.True(compat.IsCompatible);
            }
            finally
            {
                if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, true);
            }
        }

        [Fact]
        public async Task VerifyIntegrityAndAlign_RemovesReadOnlyStaleFileInCentralWithoutHashMismatch()
        {
            var fakeDrive = new FakeDriveHttpHandler();
            var (svcA, cacheA) = CreateTestService(fakeDrive);
            var (svcB, cacheB) = CreateTestService(fakeDrive);

            try
            {
                string centralA = Path.Combine(cacheA, "ReadOnlyProj", "Central", "ReadOnlyProj_Central.rvt");
                string backupDirA = Path.Combine(cacheA, "ReadOnlyProj", "Central", "ReadOnlyProj_Central_backup");
                Directory.CreateDirectory(backupDirA);
                await File.WriteAllTextAsync(centralA, "V1_RVT");
                await File.WriteAllTextAsync(Path.Combine(backupDirA, "1_1.rws"), "RWS_1");

                await svcA.CreateCloudProjectAsync("ReadOnlyProj", centralA, "Filippo");

                // Teammate B downloads v1
                await svcB.DownloadAndPrepareProjectAsync("ReadOnlyProj", null);

                // Simulate a leftover ReadOnly .dat file in B's Central backup folder
                string staleFileB = Path.Combine(cacheB, "ReadOnlyProj", "Central", "ReadOnlyProj_Central_backup", "stale_old.dat");
                await File.WriteAllTextAsync(staleFileB, "STALE_DAT");
                File.SetAttributes(staleFileB, FileAttributes.ReadOnly);

                // A publishes v2
                await File.WriteAllTextAsync(centralA, "V2_RVT");
                await svcA.UploadProjectChangesAsync("ReadOnlyProj", centralA, "Filippo", expectedBaseVersion: 1);

                // B aligns to v2 -> must remove ReadOnly stale_old.dat and report IsAligned = true
                var result = await svcB.VerifyIntegrityAndAlignAsync("ReadOnlyProj", "Francesco");
                Assert.True(result.IsAligned, result.Message);
                Assert.False(File.Exists(staleFileB));
            }
            finally
            {
                if (Directory.Exists(cacheA)) Directory.Delete(cacheA, true);
                if (Directory.Exists(cacheB)) Directory.Delete(cacheB, true);
            }
        }
    }
}
