using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Polar.DB.Typed;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 3 || !int.TryParse(args[1], out int n) || n is not (100000 or 1000000) || args[0] is not ("polar" or "sqlite"))
    throw new ArgumentException("Usage: polar|sqlite 100000|1000000 existing-root");
string root = Path.Combine(args[2], "disk-page-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    if (args[0] == "polar") RunPolar();
    else RunSqlite();
}
finally { Directory.Delete(root, true); }

void Measure(string mode, Func<int, int, IReadOnlyList<Row>> page)
{
    // First access and five subsequent observations, no cache eviction.
    foreach (int size in new[] { 5, 50 })
    foreach (int offset in new[] { 0, n / 2, n - size })
    for (int repetition = 0; repetition < 6; repetition++)
    {
        var timer = Stopwatch.StartNew();
        var rows = page(offset, size);
        double ms = timer.Elapsed.TotalMilliseconds;
        if (rows.Count != size) throw new InvalidDataException("Page size mismatch");
        for (int j = 0; j < size; j++)
        {
            int score = offset + j;
            int id = (int)(score * 17679L % n);
            if (rows[j] != new Row(id, score)) throw new InvalidDataException("Page mismatch");
        }
        Console.WriteLine($"page,{mode},{n},{size},{offset},{repetition},{ms:F6}");
    }
}

void RunPolar()
{
    string scratch = Directory.CreateDirectory(Path.Combine(root, "scratch")).FullName;
    var timer = Stopwatch.StartNew();
    using var db = new DbSet<Row>(Path.Combine(root, "db"), o => o.UseDiskBackedQueryIndexes().UseKey(x => x.Id));
    for (int start = 0; start < n; start += 20000)
        db.AddRange(Enumerable.Range(start, Math.Min(20000, n - start)).Select(i => new Row(i, (int)(i * 7919L % n))));
    Console.WriteLine($"setup,polar,{n},{timer.Elapsed.TotalMilliseconds:F6}");
    var view = db.Query().View().OrderBy(x => x.Score).OrderBy(x => x.Id);
    timer.Restart();
    using var prepared = view.PrepareDiskBacked(scratch);
    Console.WriteLine($"prepare,polar,{n},{timer.Elapsed.TotalMilliseconds:F6},{prepared.Diagnostics().OffsetBytes}");
    if (prepared.Count() != n) throw new InvalidDataException("Selection count mismatch");
    Measure("polar_prepared", (offset, size) => prepared.Page(offset, size));
}

void RunSqlite()
{
    var timer = Stopwatch.StartNew();
    string path = Path.Combine(root, "data.db");
    using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
    db.Open();
    void Execute(string sql)
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
    Execute("PRAGMA journal_mode=DELETE; PRAGMA temp_store=FILE; PRAGMA cache_size=-16384; CREATE TABLE data(id INTEGER PRIMARY KEY, score INTEGER NOT NULL)");
    using (var tx = db.BeginTransaction())
    using (var insert = db.CreateCommand())
    {
        insert.Transaction = tx; insert.CommandText = "INSERT INTO data VALUES($id,$score)";
        var id = insert.Parameters.Add("$id", SqliteType.Integer);
        var score = insert.Parameters.Add("$score", SqliteType.Integer);
        insert.Prepare();
        for (int i = 0; i < n; i++) { id.Value = i; score.Value = (int)(i * 7919L % n); insert.ExecuteNonQuery(); }
        tx.Commit();
    }
    using (var version = db.CreateCommand()) { version.CommandText = "SELECT sqlite_version()"; Console.WriteLine($"sqlite_version,{version.ExecuteScalar()}"); }
    Console.WriteLine($"setup,sqlite,{n},{timer.Elapsed.TotalMilliseconds:F6}");
    IReadOnlyList<Row> Page(string query, int offset, int size)
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = query;
        cmd.Parameters.AddWithValue("$offset", offset); cmd.Parameters.AddWithValue("$size", size);
        using var reader = cmd.ExecuteReader(); var rows = new List<Row>(size);
        while (reader.Read()) rows.Add(new(reader.GetInt32(0), reader.GetInt32(1)));
        return rows;
    }
    const string unordered = "SELECT id,score FROM data ORDER BY score,id LIMIT $size OFFSET $offset";
    Measure("sqlite_offset_no_index", (o, s) => Page(unordered, o, s));
    timer.Restart();
    long before = new FileInfo(path).Length;
    Execute("BEGIN; CREATE TABLE prepared(rank INTEGER PRIMARY KEY, id INTEGER NOT NULL); INSERT INTO prepared(id) SELECT id FROM data ORDER BY score,id; COMMIT");
    Console.WriteLine($"prepare,sqlite,{n},{timer.Elapsed.TotalMilliseconds:F6},{new FileInfo(path).Length - before}");
    const string rank = "SELECT d.id,d.score FROM prepared p JOIN data d ON d.id=p.id WHERE p.rank>$offset ORDER BY p.rank LIMIT $size";
    Measure("sqlite_materialized_rank", (o, s) => Page(rank, o, s));
    timer.Restart();
    Execute("CREATE INDEX score_order ON data(score,id)");
    Console.WriteLine($"prepare,sqlite_score_index,{n},{timer.Elapsed.TotalMilliseconds:F6}");
    Measure("sqlite_offset_indexed", (o, s) => Page(unordered, o, s));
}

internal sealed record Row(int Id, int Score);
