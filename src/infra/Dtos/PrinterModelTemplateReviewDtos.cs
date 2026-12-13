namespace Farm.Infrastructure;

/// <summary>
/// A template value that differs from a printer's stored value.
/// </summary>
public sealed record PrinterModelTemplateDifferenceDto(
    string Field,
    string Label,
    object? CurrentValue,
    object? TemplateValue,
    string? CurrentDisplayValue = null,
    string? TemplateDisplayValue = null);

/// <summary>
/// Template differences available for review on one printer.
/// </summary>
public sealed record PrinterModelTemplateReviewDto(
    Guid PrinterId,
    string PrinterName,
    string ModelName,
    string? RowVersion,
    DateTime ModelUpdatedAt,
    string ReviewFingerprint,
    bool CanManage,
    PrinterModelTemplateDifferenceDto[] Differences);

/// <summary>
/// The per-value decisions made while reviewing printer model template differences.
/// </summary>
public sealed record ApplyPrinterModelTemplateReviewDto(
    string[] AcceptedFields,
    string[] KeptFields,
    string? ExpectedRowVersion,
    DateTime ExpectedModelUpdatedAt,
    string ExpectedReviewFingerprint);
