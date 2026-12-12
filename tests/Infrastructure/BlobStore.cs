using System.Collections.Concurrent;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace OrgAI.Tests.Infrastructure;

public sealed class BlobStore : BlobServiceClient
{
  private readonly MemoryContainer _config = new();
  private readonly MemoryContainer _conversations = new();

  internal static BlobStore Shared { get; } = new();

  private BlobStore() => BlobService.Configure(this);

  internal void Reset()
  {
    _config.Clear();
    _conversations.Clear();
  }

  public override BlobContainerClient GetBlobContainerClient(string blobContainerName) => blobContainerName switch
  {
    "config" => _config,
    "conversations" => _conversations,
    _ => throw new ArgumentOutOfRangeException(nameof(blobContainerName))
  };

  public void SetConfig(string name, string text) =>
    _config.Get(name).Write(new BinaryData(text), null);

  public void FailNextUserUpload() =>
    _config.Get("users.csv").NextUploadFailure = new RequestFailedException(503, "Injected upload failure.");

  public void FailNextConversationUpload(string id, int status) =>
    _conversations.Get(id).NextUploadFailure = new RequestFailedException(status, "Injected upload failure.");

  public void ExpireLease(string id) => _conversations.Get(id).ExpireLease();

  private static Task<Response<T>> Result<T>(T value) => Task.FromResult(Response.FromValue(value, null));

  private sealed class MemoryContainer : BlobContainerClient
  {
    private readonly ConcurrentDictionary<string, MemoryBlob> _blobs = new();

    public void Clear() => _blobs.Clear();
    public MemoryBlob Get(string name) => _blobs.GetOrAdd(name, _ => new MemoryBlob());
    public override BlobClient GetBlobClient(string blobName) => Get(blobName);
  }

  private sealed class MemoryBlob : BlobClient
  {
    private BinaryData _content;
    private long _version;
    private long _leaseSequence;
    private string _leaseId;
    private ETag CurrentETag => new($"\"{_version}\"");
    public RequestFailedException NextUploadFailure { get; set; }

    public void ExpireLease()
    {
      lock (this)
        _leaseId = null;
    }

    public BlobContentInfo Write(BinaryData content, BlobRequestConditions conditions)
    {
      lock (this)
      {
        if (NextUploadFailure is { } failure)
        {
          NextUploadFailure = null;
          throw failure;
        }
        if (_leaseId != conditions?.LeaseId || (conditions?.IfMatch is { } expected && expected != CurrentETag))
          throw new RequestFailedException(412, "The write condition failed.");
        _content = content;
        _version++;
        return BlobsModelFactory.BlobContentInfo(eTag: CurrentETag);
      }
    }

    public override Task<Response<BlobContentInfo>> UploadAsync(BinaryData content, bool overwrite, CancellationToken cancellationToken)
    {
      lock (this)
      {
        if (!overwrite && _content is not null)
          throw new RequestFailedException(409, "Blob already exists.");
        return Result(Write(content, null));
      }
    }

    public override Task<Response<BlobContentInfo>> UploadAsync(BinaryData content, BlobUploadOptions options, CancellationToken cancellationToken) =>
      Result(Write(content, options?.Conditions));

    public override Task<Response<BlobDownloadResult>> DownloadContentAsync(CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      return DownloadContentAsync();
    }

    public override Task<Response<BlobDownloadResult>> DownloadContentAsync()
    {
      lock (this)
      {
        if (_content is null)
          throw new RequestFailedException(404, "Blob not found.");
        return Result(BlobsModelFactory.BlobDownloadResult(_content, BlobsModelFactory.BlobDownloadDetails(eTag: CurrentETag)));
      }
    }

    public override Task<Response<BlobProperties>> GetPropertiesAsync(BlobRequestConditions conditions, CancellationToken cancellationToken)
    {
      lock (this)
      {
        if (_content is null)
          throw new RequestFailedException(404, "Blob not found.");
        if (conditions?.LeaseId is { } leaseId && leaseId != _leaseId)
          throw new RequestFailedException(412, "Lease does not match.");
        return Result(BlobsModelFactory.BlobProperties(eTag: CurrentETag));
      }
    }

    public override Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption snapshotsOption, BlobRequestConditions conditions, CancellationToken cancellationToken)
    {
      lock (this)
      {
        if (_leaseId != conditions?.LeaseId)
          throw new RequestFailedException(412, "Lease does not match.");
        var existed = _content is not null;
        _content = null;
        return Result(existed);
      }
    }

    protected override BlobLeaseClient GetBlobLeaseClientCore(string leaseId) =>
      new MemoryLease(this, leaseId ?? $"lease-{Interlocked.Increment(ref _leaseSequence)}");

    private sealed class MemoryLease(MemoryBlob blob, string id) : BlobLeaseClient
    {
      public override string LeaseId => id;

      public override Task<Response<BlobLease>> AcquireAsync(TimeSpan duration, RequestConditions conditions, CancellationToken cancellationToken)
      {
        lock (blob)
        {
          if (blob._content is null)
            throw new RequestFailedException(404, "Blob not found.");
          if (blob._leaseId is not null)
            throw new RequestFailedException(409, "Lease already held.");
          blob._leaseId = id;
          return Result(BlobsModelFactory.BlobLease(blob.CurrentETag, DateTimeOffset.UnixEpoch, id));
        }
      }

      public override Task<Response<ReleasedObjectInfo>> ReleaseAsync(RequestConditions conditions, CancellationToken cancellationToken)
      {
        lock (blob)
        {
          if (blob._leaseId != id)
            throw new RequestFailedException(412, "Lease does not match.");
          blob._leaseId = null;
          return Result(new ReleasedObjectInfo(blob.CurrentETag, DateTimeOffset.UnixEpoch));
        }
      }
    }
  }
}
