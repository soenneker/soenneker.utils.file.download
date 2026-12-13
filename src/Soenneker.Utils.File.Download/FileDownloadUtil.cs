using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Soenneker.Utils.Retry;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Download.Abstract;
using Soenneker.Utils.HttpClientCache.Abstract;
using Soenneker.Utils.Path.Abstract;

namespace Soenneker.Utils.File.Download;

/// <inheritdoc cref="IFileDownloadUtil"/>
public sealed class FileDownloadUtil : IFileDownloadUtil
{
    private readonly ILogger<FileDownloadUtil> _logger;
    private readonly IHttpClientCache _httpClientCache;
    private readonly IPathUtil _pathUtil;
    private readonly IFileUtil _fileUtil;

    private const int _bufferSize = 128 * 1024; // 128 KB
    private const int _maxCachedRetryPolicies = 32;
    private static readonly TimeSpan _progressLogInterval = TimeSpan.FromSeconds(2);

    // Key = (maxRetries, baseDelaySecondsBits)
    private static readonly ConcurrentDictionary<(int maxRetries, long baseDelayBits), RetryPolicy> _retryPolicies = new();

    public FileDownloadUtil(ILogger<FileDownloadUtil> logger, IHttpClientCache httpClientCache, IPathUtil pathUtil, IFileUtil fileUtil)
    {
        _logger = logger;
        _httpClientCache = httpClientCache;
        _pathUtil = pathUtil;
        _fileUtil = fileUtil;
    }

    public async ValueTask<List<string>> DownloadMultiple(string directory, List<string> uris, int maxConcurrentDownloads,
        bool log = true, CancellationToken cancellationToken = default)
    {
        if (uris.Count == 0)
            return [];

        HttpClient client = await _httpClientCache.Get(nameof(FileDownloadUtil), cancellationToken: cancellationToken)
                                                  .NoSync();

        var results = new List<string>(uris.Count);

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxConcurrentDownloads,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(uris, options, async (uri, ct) =>
                      {
                          string? reservedPath = null;
                          try
                          {
                              reservedPath = await _pathUtil.GetUniqueFilePathFromUri(directory, uri, ct)
                                  .NoSync();

                              string? downloaded = await Download(uri, reservedPath, null, null, client, log, ct)
                                  .NoSync();

                              if (downloaded is not null)
                              {
                                  reservedPath = null;
                                  lock (results)
                                      results.Add(downloaded);
                              }
                          }
                          catch (OperationCanceledException) when (ct.IsCancellationRequested)
                          {
                              throw;
                          }
                          catch (Exception ex)
                          {
                              if (log)
                                  _logger.LogError(ex, "Error downloading file from {Uri}", uri);
                          }
                          finally
                          {
                              if (reservedPath is not null)
                              {
                                  try
                                  {
                                      System.IO.File.Delete(reservedPath);
                                  }
                                  catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                  {
                                      if (log)
                                          _logger.LogWarning(ex, "Could not remove download reservation {Path}", reservedPath);
                                  }
                              }
                          }
                      })
                      .NoSync();

        return results;
    }

    public async ValueTask<string?> Download(string uri, string? filePath = null, string? directory = null, string? fileExtension = null,
        HttpClient? client = null, bool log = true, CancellationToken cancellationToken = default)
    {
        client ??= await _httpClientCache.Get(nameof(FileDownloadUtil), cancellationToken: cancellationToken)
                                         .NoSync();

        if (filePath is null)
        {
            if (directory is not null && fileExtension is not null)
                filePath = await _pathUtil.GetRandomUniqueFilePath(directory, fileExtension, cancellationToken)
                                          .NoSync();
            else if (fileExtension is not null)
                filePath = await _pathUtil.GetRandomTempFilePath(fileExtension, cancellationToken)
                                          .NoSync();
            else
                throw new ArgumentException("Either filePath or fileExtension must be provided.");
        }

        try
        {
            using HttpResponseMessage response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                                                             .NoSync();

            response.EnsureSuccessStatusCode();

            await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken)
                                                     .NoSync();

            await CopyToFile(uri, filePath, input, response.Content.Headers.ContentLength, log, cancellationToken)
                .NoSync();

            return filePath;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (log)
                _logger.LogError(ex, "Failed to download file from URI ({uri})", uri);

            return null;
        }
    }

    public async ValueTask<string?> DownloadWithRetry(string uri, string? filePath = null, string? directory = null, string? fileExtension = null,
        HttpClient? client = null, int maxRetryAttempts = 3, double baseDelaySeconds = 2.0, bool log = true,
        CancellationToken cancellationToken = default)
    {
        client ??= await _httpClientCache.Get(nameof(FileDownloadUtil), cancellationToken: cancellationToken)
                                         .NoSync();

        RetryPolicy policy = GetOrCreateRetryPolicy(maxRetryAttempts, baseDelaySeconds);

        return await policy.RunAsync(ct => Download(uri, filePath, directory, fileExtension, client, log, ct), cancellationToken,
            retryIf: static result => result is null).NoSync();
    }

    public ValueTask<string?> DownloadWithRetry(string uri, string? filePath = null, string? directory = null, string? fileExtension = null,
        HttpClient? client = null, bool log = true, CancellationToken cancellationToken = default) => DownloadWithRetry(uri, filePath, directory, fileExtension,
        client, maxRetryAttempts: 3, baseDelaySeconds: 2.0, log, cancellationToken);

    public async ValueTask<string?> DownloadAsStream(string uri, string filePath, HttpClient? client = null, bool log = true,
        CancellationToken cancellationToken = default)
    {
        client ??= await _httpClientCache.Get(nameof(FileDownloadUtil), cancellationToken: cancellationToken)
                                         .NoSync();

        try
        {
            using HttpResponseMessage response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                                                             .NoSync();

            response.EnsureSuccessStatusCode();

            await using Stream responseStream = await response.Content.ReadAsStreamAsync(cancellationToken)
                                                              .NoSync();

            await CopyToFile(uri, filePath, responseStream, response.Content.Headers.ContentLength, log, cancellationToken)
                .NoSync();

            return filePath;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (log)
                _logger.LogError(ex, "Failed to download file from URI ({uri})", uri);

            return null;
        }
    }

    private ValueTask CopyToFile(string uri, string filePath, Stream source, long? contentLength, bool log, CancellationToken cancellationToken)
    {
        if (log && _logger.IsEnabled(LogLevel.Information))
            return CopyWithProgress(uri, filePath, source, contentLength, cancellationToken);

        return _fileUtil.WriteAtomically(filePath, (destination, ct) => new ValueTask(source.CopyToAsync(destination, _bufferSize, ct)),
            log: false, cancellationToken);
    }

    private async ValueTask CopyWithProgress(string uri, string filePath, Stream source, long? contentLength, CancellationToken cancellationToken)
    {
        if (contentLength is > 0)
            _logger.LogInformation("Starting download from {uri} to {filePath} ({contentLength} bytes)", uri, filePath, contentLength.Value);
        else
            _logger.LogInformation("Starting download from {uri} to {filePath} (unknown size)", uri, filePath);

        long totalBytesRead = 0;
        DateTimeOffset nextProgressLogAt = DateTimeOffset.UtcNow.Add(_progressLogInterval);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(_bufferSize);
        try
        {
            await _fileUtil.WriteAtomically(filePath, async (fileStream, ct) =>
            {
                while (true)
                {
                    int bytesRead = await source.ReadAsync(buffer.AsMemory(0, _bufferSize), ct)
                                                .NoSync();

                    if (bytesRead == 0)
                        break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct)
                                    .NoSync();

                    totalBytesRead += bytesRead;

                    DateTimeOffset now = DateTimeOffset.UtcNow;

                    if (now < nextProgressLogAt)
                        continue;

                    nextProgressLogAt = now.Add(_progressLogInterval);

                    if (contentLength is > 0)
                    {
                        int percentage = (int) Math.Min(100, totalBytesRead * 100 / contentLength.Value);
                        _logger.LogInformation("Download progress for {uri}: {percentage}% ({bytesDownloaded}/{totalBytes} bytes)", uri, percentage,
                            totalBytesRead, contentLength.Value);
                    }
                    else
                    {
                        if (_logger.IsEnabled(LogLevel.Information))
                            _logger.LogInformation("Download progress for {uri}: {bytesDownloaded} bytes", uri, totalBytesRead);
                    }
                }
            }, log: false, cancellationToken).NoSync();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        _logger.LogInformation("Finished download from {uri} to {filePath} ({bytesDownloaded} bytes)", uri, filePath, totalBytesRead);
    }

    /// <summary>
    /// Releases resources used by the current instance.
    /// </summary>
    public void Dispose()
    {
    }

    /// <summary>
    /// Asynchronously releases resources used by the current instance.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    private static RetryPolicy GetOrCreateRetryPolicy(int maxRetryAttempts, double baseDelaySeconds)
    {
        // Normalize key
        if (maxRetryAttempts <= 0)
            maxRetryAttempts = 1;

        if (baseDelaySeconds <= 0)
            baseDelaySeconds = 1;

        long bits = BitConverter.DoubleToInt64Bits(baseDelaySeconds);
        (int maxRetryAttempts, long bits) key = (maxRetryAttempts, bits);

        if (_retryPolicies.TryGetValue(key, out RetryPolicy? cached))
            return cached;

        RetryPolicy created = CreateRetryPolicy(key);

        if (_retryPolicies.Count >= _maxCachedRetryPolicies)
            return created;

        return _retryPolicies.GetOrAdd(key, created);
    }

    private static RetryPolicy CreateRetryPolicy((int maxRetries, long baseDelayBits) key)
    {
        int retries = key.maxRetries;
        double baseSeconds = BitConverter.Int64BitsToDouble(key.baseDelayBits);

        return new RetryPolicy(retries, Backoff.Custom(attempt => TimeSpan.FromSeconds(Math.Pow(baseSeconds, attempt))));
    }
}
