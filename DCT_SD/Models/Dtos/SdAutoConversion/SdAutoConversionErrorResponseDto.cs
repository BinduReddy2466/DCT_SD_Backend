namespace DCT_SD.Models.Dtos.SdAutoConversion;

// RFC 7807 Problem Details shape the SD Auto Conversion API returns for a non-2xx response (real
// samples, 2026-12-03): e.g. { "title": "Service Unavailable.", "status": 503, "detail": "Unable
// to save the image because the image storage server is unavailable.", "instance":
// "/api/SDConversion/CreateSDConversion", "traceId": "..." } and the same shape with detail
// "Unable to connect to the RD database. Please try again later." - "detail" is the only field
// worth surfacing as the failure reason; the rest is diagnostic-only.
public class SdAutoConversionErrorResponseDto
{
    public string? Title { get; set; }
    public int? Status { get; set; }
    public string? Detail { get; set; }
    public string? Instance { get; set; }
    public string? TraceId { get; set; }
}
