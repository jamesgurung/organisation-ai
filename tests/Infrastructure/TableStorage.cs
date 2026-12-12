using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;

namespace OrgAI.Tests.Infrastructure;

internal static class TableStorage
{
  internal static MemoryTableClient Conversations { get; } = new();
  internal static MemoryTableClient Review { get; } = new();
  internal static MemoryTableClient Spend { get; } = new();

  internal static TableServiceClient Client { get; } = new MemoryServiceClient();

  static TableStorage() => TableService.Configure(Client);

  private sealed class MemoryServiceClient : TableServiceClient
  {
    public override TableClient GetTableClient(string tableName) => tableName switch
    {
      "conversations" => Conversations,
      "review" => Review,
      "spend" => Spend,
      _ => throw new ArgumentOutOfRangeException(nameof(tableName))
    };
  }

  internal static void Reset()
  {
    Conversations.ResetSharedState();
    Review.ResetSharedState();
    Spend.ResetSharedState();
  }

  internal static void Isolate()
  {
    Conversations.Isolate();
    Review.Isolate();
    Spend.Isolate();
  }
}

internal sealed partial class MemoryTableClient : TableClient
{
  private sealed class State
  {
    public Dictionary<(string Partition, string Row), ITableEntity> Rows { get; } = [];
    public Queue<int> WriteFailures { get; } = [];
    public int Version { get; set; }
    public TableClient QueryClient { get; init; }
  }

  private readonly AsyncLocal<State> isolated = new();
  private State shared = new();
  private State Current => isolated.Value ?? shared;

  internal void Isolate(TableClient queryClient = null) => isolated.Value = new() { QueryClient = queryClient };
  internal void ResetSharedState() => shared = new();

  internal void FailNextWrites(params int[] statuses)
  {
    var state = Current;
    lock (state)
    {
      foreach (var status in statuses)
        state.WriteFailures.Enqueue(status);
    }
  }

  public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey,
    IEnumerable<string> select = null, CancellationToken cancellationToken = default)
  {
    var state = Current;
    lock (state)
    {
      var found = state.Rows.TryGetValue((partitionKey, rowKey), out var entity);
      return Task.FromResult<NullableResponse<T>>(found
        ? Response.FromValue(Copy<T>(entity, select), null)
        : new Missing<T>());
    }
  }

  public override Task<Response> UpsertEntityAsync<T>(T entity, TableUpdateMode mode = TableUpdateMode.Merge,
    CancellationToken cancellationToken = default) => Write(entity, addOnly: false);

  public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default) =>
    Write(entity, addOnly: true);

  public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
    CancellationToken cancellationToken = default) => Write(entity, addOnly: false, ifMatch);

  private Task<Response> Write<T>(T entity, bool addOnly, ETag? ifMatch = null) where T : ITableEntity
  {
    var state = Current;
    lock (state)
    {
      if (state.WriteFailures.TryDequeue(out var status))
        throw new RequestFailedException(status, "Scripted table write failure.");
      var key = (entity.PartitionKey, entity.RowKey);
      var exists = state.Rows.TryGetValue(key, out var current);
      if (addOnly && exists)
        throw new RequestFailedException(409, "Entity already exists.");
      if (ifMatch.HasValue && !exists)
        throw new RequestFailedException(404, "Entity does not exist.");
      if (ifMatch.HasValue && ifMatch != ETag.All && ifMatch != current.ETag)
        throw new RequestFailedException(412, "Entity changed.");

      var stored = Copy<T>(entity);
      stored.ETag = new ETag($"v{++state.Version}");
      stored.Timestamp = DateTimeOffset.UnixEpoch.AddMinutes(state.Version);
      state.Rows[key] = stored;
      return Task.FromResult<Response>(null);
    }
  }

  public override Task<Response> DeleteEntityAsync(string partitionKey, string rowKey, ETag ifMatch = default,
    CancellationToken cancellationToken = default)
  {
    var state = Current;
    lock (state)
      state.Rows.Remove((partitionKey, rowKey));
    return Task.FromResult<Response>(null);
  }

  public override AsyncPageable<T> QueryAsync<T>(Expression<Func<T, bool>> filter, int? maxPerPage = null,
    IEnumerable<string> select = null, CancellationToken cancellationToken = default) =>
    Current.QueryClient?.QueryAsync(filter, maxPerPage, select, cancellationToken) ?? Query(filter.Compile(), select);

  public override AsyncPageable<T> QueryAsync<T>(string filter = null, int? maxPerPage = null,
    IEnumerable<string> select = null, CancellationToken cancellationToken = default)
  {
    // GetReviewEntitiesAsync and GetUsageDataAsync emit equality filters joined by " or ".
    var terms = FilterTermRegex.Matches(filter ?? "");
    if (!string.IsNullOrEmpty(filter) && string.Concat(terms.Select(t => t.Value)) != filter)
      throw new NotSupportedException($"Unexpected table filter: {filter}");
    return Query<T>(row => terms.Count == 0 || terms.Any(t =>
      Equals(typeof(T).GetProperty(t.Groups[1].Value).GetValue(row), t.Groups[2].Value.Replace("''", "'"))), select);
  }

  private AsyncPageable<T> Query<T>(Func<T, bool> predicate, IEnumerable<string> select) where T : ITableEntity
  {
    var state = Current;
    lock (state)
    {
      var results = state.Rows.Values.Select(e => Copy<T>(e)).Where(predicate).Select(e => Copy<T>(e, select)).ToList();
      return AsyncPageable<T>.FromPages([Page<T>.FromValues(results, null, null)]);
    }
  }

  private static T Copy<T>(ITableEntity source, IEnumerable<string> select = null) where T : ITableEntity
  {
    var target = Activator.CreateInstance<T>();
    target.PartitionKey = source.PartitionKey;
    target.RowKey = source.RowKey;
    target.Timestamp = source.Timestamp;
    target.ETag = source.ETag;
    foreach (var property in typeof(T).GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
    {
      if (select != null && !select.Contains(property.Name)) continue;
      var original = source.GetType().GetProperty(property.Name);
      if (original != null) property.SetValue(target, original.GetValue(source));
    }
    return target;
  }

  private sealed class Missing<T> : NullableResponse<T>
  {
    public override bool HasValue => false;
    public override T Value => throw new InvalidOperationException("Entity does not exist.");
    public override Response GetRawResponse() => null;
  }

  [GeneratedRegex(@"(?:^| or )(PartitionKey|UserGroup) eq '((?:''|[^'])*)'(?=$| or )")]
  private static partial Regex FilterTermRegex { get; }
}
