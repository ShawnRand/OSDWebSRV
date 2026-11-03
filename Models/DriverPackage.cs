namespace OsdWebService.Models;

public sealed class DriverPackage
{
    public string PackageId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Manufacturer { get; init; } = string.Empty;
    public string DriverModel { get; init; } = string.Empty;
    /// <summary>Package size in KB from SMS_DriverPackage.PackageSize.</summary>
    public long SourceSizeKb { get; init; }
}
