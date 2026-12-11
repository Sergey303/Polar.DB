using Polar.DB.Typed;
using Xunit;

namespace Polar.DB.Tests;

public class TypedIndexCompositionTests
{
    private sealed record PhotoRef(int Id, string Entity, int MissingDate, string Date, string Photo, string Cassette);

    private static DbSet<PhotoRef> Open(string path) => new(path, o => o
        .UseKey(x => x.Id)
        .UseExternalKey(x => x.Entity)
        .UseIndex("entity", x => x.Entity)
        .UseIndex("cassette", x => x.Cassette)
        .UseIndex("date", x => x.Date)
        .UseCompoundIndex("gallery", i => i.By(x => x.Entity).ThenBy(x => x.MissingDate)
            .ThenBy(x => x.Date).ThenBy(x => x.Photo))
        .UseCompoundIndex("reverse-date", i => i.By(x => x.Date, descending: true).ThenBy(x => x.Id)));

    [Fact]
    public void CompoundPrefix_OrdersAndPagesWithoutDuplicates_AndSurvivesReopen()
    {
        string path = NewPath();
        try
        {
            using (var db = Open(path))
            {
                db.AddRange(new[] { new PhotoRef(1, "p", 0, "1950-01-01", "b", "A"),
                    new PhotoRef(2, "p", 1, "", "z", "A"),
                    new PhotoRef(3, "p", 0, "1940-01-01", "c", "B"),
                    new PhotoRef(4, "org", 0, "1930-01-01", "a", "A"),
                    new PhotoRef(5, "p", 0, "1950-01-01", "a", "A") });
                AssertGallery(db);
                Assert.Equal(4, db.Find(x => x.Entity, "p").Count);
                var prepared = db.Index("gallery").Equal("p").Prepare();
                db.Append(new PhotoRef(6, "p", 0, "1920-01-01", "first", "A"));
                Assert.Throws<InvalidOperationException>(() => prepared.Page(0, 1));
                Assert.Equal(6, db.Index("gallery").Equal("p").Page(0, 1).Single().Id);
                Assert.Equal(5L, db.Index("gallery").Equal("p").Count());
            }
            using var reopened = Open(path);
            Assert.Equal(new[] { 6, 3, 5, 1, 2 }, reopened.Index("gallery").Equal("p").Page(0, 20).Select(x => x.Id));
        }
        finally { Directory.Delete(path, true); }
    }

    private static void AssertGallery(DbSet<PhotoRef> db)
    {
        var gallery = db.Index("gallery").Equal("p");
        Assert.Equal("contiguous-index-range", gallery.Explain().Strategy);
        Assert.Equal(4L, gallery.Explain().MatchingRows);
        var page = gallery.PageWithTotal(1, 2);
        Assert.Equal(4L, page.Total);
        Assert.Equal(new[] { 5, 1 }, page.Items.Select(x => x.Id));
        Assert.Equal(2, gallery.Page(3, 20).Single().Id);
        Assert.Empty(gallery.Page(long.MaxValue, 20));
        Assert.Equal(new[] { 5, 1 }, db.Index("gallery").Equal("p", 0, "1950-01-01").Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 5, 1, 2 }, gallery.Intersect(db.Index("cassette").Equal("A")).Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 3, 5, 1, 2 }, gallery.Intersect(db.Index("cassette").In(new[] { "A", "B", "A" })).Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 3 }, gallery.Except(db.Index("cassette").Equal("A")).Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 1, 3, 5 }, db.Index("date").StartsWith("19").Intersect(gallery).OrderByIndex("reverse-date").Page(0, 20).Select(x => x.Id).Order());
        Assert.Equal(new[] { 1, 5, 3 }, db.Index("reverse-date").Between("1940-01-01", "1950-01-01").Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 1, 5 }, db.Index("reverse-date").GreaterThan("1940-01-01").Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 3, 5, 1 }, db.Query().Equal(x => x.Entity, "p")
            .OrGroup(g => g.Equal(x => x.Date, "1940-01-01").Equal(x => x.Date, "1950-01-01"))
            .OrderByIndex("gallery").Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 1, 2, 3, 5 }, db.Query().Equal(x => x.Entity, "p").Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 1, 5 }, db.Index("reverse-date").StartsWith("1950").Page(0, 20).Select(x => x.Id));
        Assert.Equal(new[] { 1, 5 }, db.Index("reverse-date").Between("1940-01-01", "1950-01-01", false, true).Page(0, 20).Select(x => x.Id));
        Assert.Empty(db.Query().In(x => x.Entity, Array.Empty<string>()).Page(0, 10));
        Assert.Throws<ArgumentException>(() => db.Index("gallery").Equal(1).Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => gallery.Page(-1, 1));
    }

    [Fact]
    public void DeepPage_OnlyConstructsRequestedTypedRows_AndSupportsIndependentComposition()
    {
        string path = NewPath();
        try
        {
            using var db = new DbSet<CountedRow>(path, o => o.UseKey(x => x.Id)
                .UseIndex("entity", x => x.Entity)
                .UseIndex("cassette", x => x.Cassette)
                .UseCompoundIndex("gallery", i => i.By(x => x.Entity).ThenBy(x => x.Date).ThenBy(x => x.Id)));
            db.AddRange(Enumerable.Range(0, 10000).Select(i => new CountedRow(i, i < 9000 ? "p" : "org", i, i % 2)));
            CountedRow.Constructions = 0;
            var query = db.Index("gallery").Equal("p");
            var page = query.PageWithTotal(8000, 3);
            Assert.Equal(9000L, page.Total);
            Assert.Equal(new[] { 8000, 8001, 8002 }, page.Items.Select(x => x.Id));
            Assert.Equal(3, CountedRow.Constructions);
            CountedRow.Constructions = 0;
            var prepared = query.Intersect(db.Index("cassette").Equal(1)).Prepare();
            Assert.Equal(4500L, prepared.Count());
            Assert.Equal(new[] { 8001, 8003 }, prepared.Page(4000, 2).Select(x => x.Id));
            Assert.Equal(2, CountedRow.Constructions);
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public void CrossTableCompositionRejected()
    {
        string a = NewPath(), b = NewPath();
        try
        {
            using var left = Open(a);
            using var right = Open(b);
            Assert.Throws<ArgumentException>(() => left.Query().Intersect(right.Query()));
        }
        finally { Directory.Delete(a, true); Directory.Delete(b, true); }
    }

    private static string NewPath()
    {
        string path = Path.Combine(Path.GetTempPath(), "PolarComposeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public sealed class CountedRow
    {
        public static int Constructions;
        public int Id { get; }
        public string Entity { get; }
        public int Date { get; }
        public int Cassette { get; }
        public CountedRow(int id, string entity, int date, int cassette)
        {
            Id = id; Entity = entity; Date = date; Cassette = cassette;
            Constructions++;
        }
    }
}
