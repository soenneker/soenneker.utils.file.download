using System.Threading.Tasks;
using System.IO;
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
    public async Task Failed_batch_download_removes_only_its_reservation(CancellationToken cancellationToken)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        string existing = System.IO.Path.Combine(directory.FullName, "file.txt");
        try
        {
            await System.IO.File.WriteAllTextAsync(existing, "original", cancellationToken);
            var results = await _util.DownloadMultiple(directory.FullName, ["file:///file.txt"], 1, false, cancellationToken);
            await Assert.That(results.Count).IsEqualTo(0);
            await Assert.That(directory.GetFiles().Length).IsEqualTo(1);
            await Assert.That(await System.IO.File.ReadAllTextAsync(existing, cancellationToken)).IsEqualTo("original");
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
