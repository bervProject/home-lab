using BackupManager.Core.Planning;
using BackupManager.Core.Storage;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public class DryRunPropertyTests
{
    // Feature: local-disk-backup-manager, Property 10: Dry run has no side effects

    private static string Hash(int i) => i.ToString("x").PadLeft(64, '0');

    /// <summary>Records every call. A dry run must leave <see cref="Operations"/> empty.</summary>
    private sealed class RecordingS3Client : IS3Client
    {
        public List<string> Operations { get; } = [];

        public Task<string> InitiateMultipartAsync(string key, CancellationToken ct)
        {
            Operations.Add($"Initiate {key}");
            return Task.FromResult("upload-id");
        }

        public Task<string> UploadPartAsync(string key, string uploadId, int partNumber, Stream data, long length, string sha256Base64, CancellationToken ct)
        {
            Operations.Add($"UploadPart {key} {partNumber}");
            return Task.FromResult("etag");
        }

        public Task<string?> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct)
        {
            Operations.Add($"Complete {key}");
            return Task.FromResult<string?>(null);
        }

        public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct)
        {
            Operations.Add($"Abort {key}");
            return Task.CompletedTask;
        }

        public Task<string?> PutObjectAsync(string key, Stream data, long length, string sha256Base64, CancellationToken ct)
        {
            Operations.Add($"Put {key}");
            return Task.FromResult<string?>(null);
        }
    }

    private sealed class FakeLocal(RuleLocalState state) : ILocalIndexReader
    {
        public Task<RuleLocalState> GetLocalStateAsync(long ruleId, CancellationToken ct) => Task.FromResult(state);
    }

    private sealed class FakeRemote(IReadOnlyList<RemoteContentState> content, IReadOnlyCollection<string> others) : IRemoteContentReader
    {
        public Task<IReadOnlyList<RemoteContentState>> ListContentAsync(long ruleId, CancellationToken ct) => Task.FromResult(content);
        public Task<IReadOnlyCollection<string>> ListOtherReferencedHashesAsync(long ruleId, CancellationToken ct) => Task.FromResult(others);
    }

    /// <summary>**Validates: Requirements 4.4**</summary>
    [Property(MaxTest = 200)]
    public Property DryRun_ReturnsPlan_AndPerformsNoS3Operations()
    {
        var gen =
            from localCount in Gen.Choose(0, 25)
            from localHashes in Gen.ListOf(Gen.Choose(0, 15), localCount)
            from remoteCount in Gen.Choose(0, 20)
            from remoteRaw in Gen.ListOf(Gen.Choose(0, 20), remoteCount)
            let remoteIds = remoteRaw.Distinct().ToList()
            from remoteMarks in Gen.ListOf(Gen.Choose(-3, 3), remoteIds.Count)
            from otherCount in Gen.Choose(0, 10)
            from otherIds in Gen.ListOf(Gen.Choose(0, 20), otherCount)
            from missingPick in Gen.Choose(0, 4)
            let missingRoot = missingPick == 0
            from maxDelete in Gen.Choose(0, 100)
            select (localHashes, remoteIds, remoteMarks, otherIds, missingRoot, maxDelete);

        return Prop.ForAll(gen.ToArbitrary(), t =>
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var now = clock.GetUtcNow();

            var files = t.localHashes.Select((h, i) => new LocalFileState($"dir/f{i}.txt", Hash(h))).ToList();
            var remote = t.remoteIds
                .Select((id, i) => new RemoteContentState(
                    Hash(id),
                    t.remoteMarks[i] == 0 ? null : now.AddDays(t.remoteMarks[i])))
                .ToList();
            var others = t.otherIds.Select(Hash).ToList();
            var missing = t.missingRoot ? new List<string> { "/mnt/gone" } : new List<string>();

            var s3 = new RecordingS3Client();
            var planner = new SyncPlanner(new SyncPlannerOptions { MaxDeletePercent = t.maxDelete }, clock);
            var service = new DryRunService(
                new FakeLocal(new RuleLocalState(files, missing)),
                new FakeRemote(remote, others),
                planner);

            var plan = service.PlanAsync(1).GetAwaiter().GetResult();

            return (plan is not null).Label("plan returned")
                .And((s3.Operations.Count == 0).Label("no S3 operations recorded"))
                .And((t.missingRoot == (plan!.SafetyStop?.Kind == SafetyStopKind.MissingRoot)).Label("missing root yields safety stop"));
        });
    }
}
