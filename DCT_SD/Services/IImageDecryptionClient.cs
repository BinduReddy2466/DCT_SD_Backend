using DCT_SD.Models.Dtos.ImageDecryption;

namespace DCT_SD.Services;

// Talks to the client's existing Image Decryption API (GetFileBinaryImage) - the third external
// HTTP dependency in this app, alongside IRdFetchApiClient and ISdAutoConversionClient. Base URL
// is config only (ImageDecryption:BaseUrl), never hardcoded - see
// Extensions/ServiceCollectionExtensions.cs. The single common entry point every supporting-
// document image viewer (Migration Monitoring, Manual Validation) goes through, so decryption
// logic lives here exactly once rather than being duplicated per controller.
public interface IImageDecryptionClient
{
    Task<ImageDecryptionResult> GetDecryptedImageAsync(string filePath, CancellationToken cancellationToken = default);

    // GetFileBinaryImageBase64String (client confirmation, 2026-12-03): for a Duplicate SD result,
    // the SD Auto Conversion API's own DestinationPath field is an ENCRYPTED Base64 string, not a
    // directly-renderable image - it has to be decrypted through this separate endpoint (by value,
    // not by file path) before it can be shown as the PHILARIS-RD comparison image.
    Task<ImageDecryptionResult> GetDecryptedImageFromBase64Async(string fileName, string encryptedBase64, CancellationToken cancellationToken = default);
}
