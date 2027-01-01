using VRCX.Vrchat;

namespace VRCX.Common.Tests;

// The file id and version in a VRChat file URL, read as the original's extractFileId and
// extractFileVersion (src/shared/utils/fileUtils.js) read them.
public class VrchatFileUrlTests
{
    [Test]
    [Arguments("https://api.vrchat.cloud/api/1/file/file_abc-1/3/file", "file_abc-1", 3)]
    [Arguments("https://api.vrchat.cloud/api/1/image/file_abc-1/12/256", "file_abc-1", 12)]
    [Arguments("https://api.vrchat.cloud/api/1/FILE/FILE_ABC/4/file", null, 4)]
    [Arguments("https://files.vrchat.cloud/thumbnails/file_abc.png", "file_abc", null)]
    [Arguments("https://img/icon.png", null, null)]
    [Arguments("", null, null)]
    [Arguments(null, null, null)]
    public async Task The_id_and_version_come_from_the_url(string? url, string? fileId, int? version)
    {
        await Assert.That(VrchatFileUrl.FileId(url)).IsEqualTo(fileId);
        await Assert.That(VrchatFileUrl.Version(url)).IsEqualTo(version);
    }
}
