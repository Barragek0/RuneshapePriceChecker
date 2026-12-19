namespace RuneshapePriceChecker.Configuration;

public sealed class WindowOptions
{
    public ControllerFrameOptions? ControllerFrame { get; set; }
    public bool InitialSetupComplete { get; set; }
    public int? CustomOffsetX { get; set; }
    public int? CustomOffsetY { get; set; }
    public int? CustomWidth { get; set; }
    public int? CustomHeight { get; set; }
}

public sealed class ControllerFrameOptions
{
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}
