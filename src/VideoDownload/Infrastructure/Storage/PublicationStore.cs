using System.Text;
using VideoDownload.Manifests;

namespace VideoDownload.Infrastructure.Storage;

public sealed class PublicationStore(LocalData local) : IPublicationStore
{
    private string Index(string source) => local.Location("catalog-" + ManifestLibrary.Hash(Encoding.UTF8.GetBytes(source)) + ".json");

    public PublicationIndex? Load(string source)
    {
        var path = Index(source);
        if (!File.Exists(path)) return null;
        var index = JsonSerializer.Deserialize<PublicationIndex>(File.ReadAllBytes(path));
        if (index?.Items == null || index.Items.Any(i => i?.Version == null || i.Id == null ||
            i.Id.Length == 0 && (!i.Version.MetadataOnly || i.Address == null) ||
            string.IsNullOrEmpty(i.Title) || string.IsNullOrEmpty(i.Version.Revision)))
            throw new InvalidDataException("推荐目录缓存损坏，请重新检查。");
        return index;
    }

    public void Save(string source, PublicationIndex index) => LocalData.Atomic(Index(source), JsonSerializer.SerializeToUtf8Bytes(index));

    public string NewPath()
    {
        var dir = Directory.CreateDirectory(local.Location("courses"));
        return Path.Combine(dir.FullName, $"{Guid.NewGuid():N}.json");
    }
}
