using Polar.DB.Typed.Transactions;
using Polar.DB.Typed.Concurrency;
using Polar.DB.Typed.Schema;

namespace Polar.DB.Typed;

/// <summary>Exclusive owner of an explicitly managed database root.</summary>
public sealed class CoordinatedDatabase : IDisposable
{
    internal const string MarkerName = ".polar-coordinated-v1";
    private readonly string _root;
    private readonly FileStream _lease;
    private readonly object _gate = new();
    private readonly Dictionary<string, IDisposable> _tables = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed, _failed;
    private long _revision;
    public Guid DatabaseId { get; }
    public long CommittedRevision { get { lock (_gate) { EnsureUsable(); return _revision; } } }
    internal Action<int>? AfterPublicationStep { get; set; }

    public CoordinatedDatabase(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _root = Path.GetFullPath(rootPath);
        Directory.CreateDirectory(_root);
        if ((File.GetAttributes(_root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Linked database roots are unsupported.");
        _lease = new FileStream(Path.Combine(_root, ".polar-coordinated.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            string marker = Path.Combine(_root, MarkerName);
            if (!File.Exists(marker))
            {
                if (Directory.EnumerateFileSystemEntries(_root).Any(p =>
                    Path.GetFileName(p) != ".polar-coordinated.lock"))
                    throw new InvalidOperationException("A new coordinated root must be empty.");
                DatabaseId = BatchRevisionStore.Initialize(_root);
            }
            else DatabaseId = BatchRevisionStore.ReadIdentity(_root);
            _revision = RedoRecovery.Recover(_root, DatabaseId, BatchRevisionStore.Load(_root, DatabaseId));
        }
        catch { _lease.Dispose(); throw; }
    }

    public DbSet<T> OpenTable<T>(Action<DbSetOptions<T>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new DbSetOptions<T>();
        configure(options);
        string name = options.StorageNameValue ?? SchemeBuilder.DefaultStorageName(typeof(T));
        if (!Transactions.RedoJournal.ValidName(name))
            throw new ArgumentException("Invalid coordinated table name.");
        lock (_gate)
        {
            EnsureUsable();
            if (_tables.ContainsKey(name)) throw new InvalidOperationException("Table already opened.");
            string path = Path.Combine(_root, name);
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Linked tables are unsupported.");
            var table = new DbSet<T>(_root, options, coordinated: true);
            _tables.Add(name, table);
            return table;
        }
    }

    public CoordinatedWriteBatch BeginBatch() => new(this);

    internal void Commit(IReadOnlyList<Transactions.IBatchTable> tables)
    {
        lock (_gate)
        {
            EnsureUsable();
            if (tables.Count == 0) return;
            if (tables.Count > 1024) throw new InvalidOperationException("Too many batch tables.");
            foreach (var table in tables)
                if (!_tables.Values.Any(t => ReferenceEquals(t, table.Table)))
                    throw new InvalidOperationException("Batch table is not owned by this database.");

            var dependencies = new QueryDependencies(tables[0].Dependency);
            foreach (var table in tables.Skip(1))
                dependencies = dependencies.Combine(new QueryDependencies(table.Dependency));
            dependencies.Execute(() =>
            {
                var prepared = new List<PreparedBatchTable>();
                long bytes = 0;
                foreach (var table in tables)
                {
                    var item = table.Prepare();
                    bytes += item.Entry.Payload.Length;
                    if (bytes > RedoJournal.MaxBytes) throw new InvalidOperationException("Batch exceeds journal budget.");
                    prepared.Add(item);
                }
                long next = checked(_revision + 1);
                RedoJournal.Publish(_root, DatabaseId, next, prepared.Select(p => p.Entry).ToArray());
                try
                {
                    AfterPublicationStep?.Invoke(-1);
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        prepared[i].Apply();
                        AfterPublicationStep?.Invoke(i);
                    }
                    BatchRevisionStore.Save(_root, DatabaseId, next);
                    AfterPublicationStep?.Invoke(prepared.Count);
                    RedoJournal.Complete(_root);
                    _revision = next;
                }
                catch
                {
                    _failed = true;
                    foreach (var p in prepared) p.Poison();
                    throw;
                }
                return true;
            });
        }
    }

    private void EnsureUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed) throw new InvalidOperationException("Committed batch pending recovery; reopen database.");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            List<Exception> errors = new();
            foreach (var table in _tables.Values)
                try { table.Dispose(); } catch (Exception ex) { errors.Add(ex); }
            _lease.Dispose();
            if (errors.Count != 0) throw new AggregateException(errors);
        }
    }
}
