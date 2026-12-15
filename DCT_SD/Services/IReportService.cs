using DCT_SD.Models.Dtos.Reports;

namespace DCT_SD.Services;

public interface IReportService
{
    Task<IReadOnlyList<ReportFilterFieldDto>> GetFilterFieldsAsync(string reportType, CancellationToken cancellationToken = default);

    // Shared server-side gate for both GetPreviewAsync (AJAX Search/pagination) and GenerateAsync
    // (Excel download) - both accept the same raw filters dictionary, so this parses DateFrom/
    // DateTo from it and defers the actual From<=To/future-date rule to the one shared
    // Helpers/DateRangeFilter.TryValidate used by every other module's controller, with a message
    // using this report type's own "Date From"/"Date To" field wording (see GetFilterFieldsAsync).
    bool TryValidateDateRange(string reportType, IDictionary<string, string?> filters, out string? errorMessage);

    // Paged, on-screen preview of the currently-matching records - same filters and columns as
    // the eventual Excel download, just formatted as display strings for the results table.
    Task<ReportPreviewDto> GetPreviewAsync(string reportType, IDictionary<string, string?> filters, int pageNumber, int pageSize, CancellationToken cancellationToken = default);

    Task<ReportGenerationResult> GenerateAsync(string reportType, IDictionary<string, string?> filters, CancellationToken cancellationToken = default);
}
