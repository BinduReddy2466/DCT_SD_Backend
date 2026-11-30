namespace DCT_SD.Models.Dtos.ManualValidation;

// One entry of SaveManualValidationRequestDto.DocumentRenamesJson - a single pending Image File
// Name edit for one supporting document, submitted only as part of Save (client requirement,
// 2026-11-30).
public class DocumentRenameItemDto
{
    public int Index { get; set; }
    public string FileName { get; set; } = string.Empty;
}
