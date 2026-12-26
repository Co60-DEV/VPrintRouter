namespace VPrintRouter.Shared;

/// <summary>Single source of truth for the product version, edition and developer info.
/// Linked into both VPrintRouter.csproj and VPrintRouterSetup.csproj.</summary>
public static class ProductInfo
{
    public const string Name = "VPrint Router";
    public const string Version = "1.3.0";
    public const string Edition = "Community";
    public const string BuildDate = "2026-12-26";

    public const string ReleaseLabel = Version + " " + Edition;
    public const string ShortVersion = "Версия " + ReleaseLabel;
    public const string FullVersion = "Версия " + ReleaseLabel + " · сборка " + BuildDate;

    public const string Developer = "Николай Николаевич К. (Cobalt60)";
    public const string Website = "www.co60.ru";
}
