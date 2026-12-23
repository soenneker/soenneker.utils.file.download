using Soenneker.Utils.File.Abstract;
using System.Threading.Tasks;
using System.IO;
using System.Net.Http;
using System.Threading;
using Soenneker.Utils.File.Download.Abstract;
using Soenneker.Tests.HostedUnit;


namespace Soenneker.Utils.File.Download.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class FileDownloadUtilTests : HostedUnitTest
{
    private readonly IFileDownloadUtil _util;

    public FileDownloadUtilTests(Host host) : base(host)
    {
        _util = Resolve<IFileDownloadUtil>(true);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Download_preserves_the_response_body(bool log, CancellationToken cancellationToken)
    {
        byte[] payload = new byte[150_000];
        new System.Random(42).NextBytes(payload);
        using var client = new HttpClient(new DownloadHandler(payload));
        DirectoryInfo directory = System.IO.Directory.CreateTempSubdirectory();
        try
        {
            string path = System.IO.Path.Combine(directory.FullName, "response.bin");
            string? result = await _util.Download("https://example.invalid/response.bin", filePath: path, client: client,
                log: log, cancellationToken: cancellationToken);
            await Assert.That(result).IsEqualTo(path);
            byte[] saved = await Resolve<IFileUtil>(true).ReadToBytes(path, cancellationToken: cancellationToken);
            await Assert.That(System.Linq.Enumerable.SequenceEqual(saved, payload)).IsTrue();
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task Failed_batch_download_removes_only_its_reservation(CancellationToken cancellationToken)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        string existing = System.IO.Path.Combine(directory.FullName, "file.txt");
        try
        {
            await Resolve<IFileUtil>(true).Write(existing, "original", cancellationToken: cancellationToken);
            var results = await _util.DownloadMultiple(directory.FullName, ["file:///file.txt"], 1, false, cancellationToken);
            await Assert.That(results.Count).IsEqualTo(0);
            await Assert.That(directory.GetFiles().Length).IsEqualTo(1);
            await Assert.That(await Resolve<IFileUtil>(true).Read(existing, cancellationToken: cancellationToken)).IsEqualTo("original");
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
