using Common;
using Polar.DB.Typed;

namespace GetStarted.TypedDbSet;

internal static partial class Program
{
    // Input records are assumed to have already passed the application's complete
    // authorization and semantic checks (including visible reflection type and edges).
    public sealed record GalleryDocument(string Id, string Name, string SortDate, string DisplayDate, string Uri);
    public sealed record VisibleReflection(string EntityId, string PhotoId, string SortDate, string DisplayDate);
    public sealed record GalleryLink(string Key, string EntityId, string PhotoId,
        int MissingDate, string SortDate, string DisplayDate);
    public sealed record GalleryCard(string PhotoId, string Name, string DisplayDate, string Uri);

    private static void RunPhotoReflectionPaging()
    {
        string path = DbPath.Create();
        using var photos = new DbSet<GalleryDocument>(path, o => o.Name("photos").UseKey(x => x.Id));
        using var links = new DbSet<GalleryLink>(path, o => o.Name("photo-links").UseKey(x => x.Key)
            .UseIndex("date", x => x.SortDate)
            .UseCompoundIndex("gallery", i => i.By(x => x.EntityId)
                .ThenBy(x => x.MissingDate).ThenBy(x => x.SortDate).ThenBy(x => x.PhotoId)));

        var documents = new[]
        {
            new GalleryDocument("photo-a", "Научный совет", "1950-01-01", "1950", "demo:a"),
            new GalleryDocument("photo-b", "Экспедиция", "1941-06-01", "Июнь 1941", "demo:b"),
            new GalleryDocument("photo-c", "Лаборатория", "", "", "demo:c"),
            new GalleryDocument("photo-d", "Конференция", "1950-01-01", "1950", "demo:d")
        };
        photos.AddRange(documents);

        // Reflection dates take precedence over photo dates. If multiple visible
        // reflections link the same entity/photo, select the earliest known one.
        var reflections = new[]
        {
            new VisibleReflection("person-1", "photo-a", "", ""),
            new VisibleReflection("person-1", "photo-a", "1955-01-01", "1955"),
            new VisibleReflection("person-1", "photo-a", "1950-01-01", "1950"),
            new VisibleReflection("person-1", "photo-b", "", ""),
            new VisibleReflection("person-1", "photo-c", "", ""),
            new VisibleReflection("person-1", "photo-d", "", ""),
            new VisibleReflection("organization-1", "photo-b", "1940-01-01", "1940"),
            new VisibleReflection("organization-1", "photo-d", "", ""),
            new VisibleReflection("person-1", "not-visible", "", "")
        };
        links.AddRange(BuildGalleryLinks(reflections, documents));
        var first = ReadGallery(links, photos, "person-1", 0, 2);
        var second = ReadGallery(links, photos, "person-1", 2, 2);
        var organization = ReadGallery(links, photos, "organization-1", 0, 2);
        Check.Equal(4L, first.Total, "Duplicate reflections count once; missing document excluded");
        Check.SequenceEqual(new[] { "photo-b", "photo-a" }, first.Items.Select(x => x.PhotoId), "First page");
        Check.SequenceEqual(new[] { "photo-d", "photo-c" }, second.Items.Select(x => x.PhotoId), "Second page, unknown date last");
        Check.Equal(2L, organization.Total, "Organization has an independent gallery");
        Check.Equal("1940", organization.Items[0].DisplayDate, "Reflection date overrides document date");

        Console.WriteLine($"Person: {first.Total} visible photos; pages of two");
        foreach (var page in new[] { first, second })
        {
            Console.WriteLine($"  offset={page.Offset}");
            foreach (var card in page.Items)
                Console.WriteLine($"    {card.DisplayDate} | {card.Name} | {card.PhotoId}");
        }
        Console.WriteLine($"Organization: {organization.Total} visible photos");
    }

    private static IEnumerable<GalleryLink> BuildGalleryLinks(IEnumerable<VisibleReflection> reflections,
        IEnumerable<GalleryDocument> visiblePhotos)
    {
        var documents = visiblePhotos.ToDictionary(x => x.Id, StringComparer.Ordinal);
        foreach (var group in reflections.GroupBy(x => (x.EntityId, x.PhotoId)))
        {
            if (!documents.TryGetValue(group.Key.PhotoId, out var document)) continue;
            var reflection = group.Where(x => x.SortDate.Length != 0)
                .OrderBy(x => x.SortDate, StringComparer.Ordinal)
                .ThenBy(x => x.DisplayDate, StringComparer.Ordinal).FirstOrDefault();
            string sortDate = reflection?.SortDate ?? document.SortDate;
            string displayDate = reflection?.DisplayDate ?? document.DisplayDate;
            // Length-prefixed entity ID makes the pair encoding unambiguous.
            string key = $"{group.Key.EntityId.Length}:{group.Key.EntityId}{group.Key.PhotoId}";
            yield return new GalleryLink(key, group.Key.EntityId, group.Key.PhotoId,
                sortDate.Length == 0 ? 1 : 0, sortDate, displayDate);
        }
    }

    private static IndexPage<GalleryCard> ReadGallery(DbSet<GalleryLink> links, DbSet<GalleryDocument> photos,
        string authorizedCanonicalEntityId, long offset, int limit)
    {
        // The two tables belong to the same immutable generation + visibility scope.
        var page = links.Index("gallery").Equal(authorizedCanonicalEntityId).PageWithTotal(offset, limit);
        return new IndexPage<GalleryCard>(page.Total, page.Offset, page.Items.Select(link =>
        {
            var photo = photos.GetByKey(link.PhotoId);
            return new GalleryCard(photo.Id, photo.Name,
                link.MissingDate == 1 ? "Дата неизвестна" : link.DisplayDate, photo.Uri);
        }).ToArray());
    }
}
