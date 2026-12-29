using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace LogisticsTenderDemo.Integrations;

/// <summary>Stores archive copies of signed contracts. An interface, so the services do not depend on Azure.</summary>
public interface IContractArchive
{
    /// <summary>The same contract always gets the same name, which makes a repeated upload harmless.</summary>
    string NameFor(Guid contractId);

    /// <summary>Stores the document once. A second call for an existing name keeps the first copy.</summary>
    Task StoreAsync(string name, BinaryData document, CancellationToken ct);

    /// <summary>Opens a stored document, or returns null if it does not exist.</summary>
    Task<Stream?> OpenReadAsync(string name, CancellationToken ct);
}

/// <summary>Azure Blob Storage. Locally Azurite, in Azure a storage account reached with a managed identity.</summary>
public sealed class BlobContractArchive(BlobServiceClient service, string containerName) : IContractArchive, IDisposable
{
    public const string DefaultContainer = "contract-archive";

    private readonly BlobContainerClient _container = service.GetBlobContainerClient(containerName);
    private readonly SemaphoreSlim _containerLock = new(1, 1);
    private bool _containerReady;

    public string NameFor(Guid contractId) => $"contracts/{contractId:D}.json";

    public async Task StoreAsync(string name, BinaryData document, CancellationToken ct)
    {
        await EnsureContainerAsync(ct);
        try
        {
            // If-None-Match: * makes the upload create-only. An archive copy is never overwritten, which is what an
            // archive should guarantee and what makes a retry after a crash safe.
            await _container.GetBlobClient(name).UploadAsync(document, new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" }
            }, ct);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobAlreadyExists)
        {
            // Stored by an earlier attempt whose database update did not finish. Keep that copy.
        }
    }

    public async Task<Stream?> OpenReadAsync(string name, CancellationToken ct)
    {
        try
        {
            var download = await _container.GetBlobClient(name).DownloadStreamingAsync(cancellationToken: ct);
            return download.Value.Content;
        }
        catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status404NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates the container on first use, so Azurite needs no setup step. In Azure the infrastructure creates it
    /// and the managed identity may lack the right to create containers, so an existing container is not touched.
    /// </summary>
    private async Task EnsureContainerAsync(CancellationToken ct)
    {
        // Double-checked: callers that waited for the lock see that the first caller has finished.
        if (Volatile.Read(ref _containerReady))
            return;
        await _containerLock.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _containerReady))
                return;
            if (!await _container.ExistsAsync(ct))
                await _container.CreateIfNotExistsAsync(cancellationToken: ct);
            Volatile.Write(ref _containerReady, true);
        }
        finally
        {
            _containerLock.Release();
        }
    }

    public void Dispose() => _containerLock.Dispose();
}
