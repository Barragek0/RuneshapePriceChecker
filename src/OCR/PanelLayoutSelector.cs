using Microsoft.Extensions.Options;

namespace RuneshapePriceChecker.OCR;

/// <summary>Track each panel independently so frames from two positions cannot form one streak.</summary>
internal sealed class PanelLayoutSelector(IOptionsMonitor<OcrOptions> options)
{
    private readonly LeaguePanelDetector _primary = new(options);
    private readonly LeaguePanelDetector _controller = new(options);
    private int _challengerFrames;
    private bool _visible;

    public bool ControllerActive { get; private set; }

    public bool Update(Bitmap? primary, Bitmap? controller)
    {
        ListDetectorDiag? keyboard = null;
        ListDetectorDiag? gamepad = null;
        var keyboardOpen = primary is not null && _primary.Update(primary, out keyboard);
        var controllerOpen = controller is not null && _controller.Update(controller, out gamepad);

        var wasVisible = _visible;
        _visible = keyboardOpen || controllerOpen;
        if (!keyboardOpen || !controllerOpen)
        {
            _challengerFrames = 0;
            if (keyboardOpen || controllerOpen) ControllerActive = controllerOpen;
            return _visible;
        }

        // Overlapping frames can both see parchment. Require a sustained brightness
        // advantage before moving an already visible overlay.
        var advantage = gamepad!.AvgBrightness - keyboard!.AvgBrightness;
        if (!wasVisible)
        {
            ControllerActive = advantage > 0;
            return true;
        }
        if (ControllerActive) advantage = -advantage;
        _challengerFrames = advantage > 12 ? _challengerFrames + 1 : 0;
        if (_challengerFrames >= 3)
        {
            ControllerActive = !ControllerActive;
            _challengerFrames = 0;
        }
        return true;
    }
}
