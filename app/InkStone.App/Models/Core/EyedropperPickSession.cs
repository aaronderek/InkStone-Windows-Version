using System;
using InkStone.App.Native;

namespace InkStone.App.Models;

/// <summary>
/// Re-entrancy-safe eyedropper sampling state machine shared by Alt temporary eyedropper
/// and the dedicated Picker tool. Guards against synchronous StateSynced feedback loops
/// when SetForegroundColor notifies listeners while a pick gesture is active.
/// </summary>
public sealed class EyedropperPickSession
{
    public bool IsActive { get; private set; }
    public bool IsSampling { get; private set; }
    public RgbColor? PreviousColor { get; private set; }
    public RgbColor? LastSampledColor { get; private set; }
    public bool DidSample { get; private set; }
    public (int X, int Y)? LastDocPixel { get; private set; }
    public bool ShowedHiddenToast { get; private set; }

    public bool CanResampleOnStateSync => IsActive && !IsSampling;

    public void Begin(RgbColor? previousColor)
    {
        IsActive = true;
        IsSampling = false;
        PreviousColor = previousColor;
        LastSampledColor = null;
        DidSample = false;
        LastDocPixel = null;
        ShowedHiddenToast = false;
    }

    public bool Sample(
        double docX,
        double docY,
        bool forceSample,
        bool isEditingMask,
        InkEyedropperSampleSource sampleSource,
        bool isActiveLayerEffectivelyVisible,
        bool isTransparentForeground,
        RgbColor currentForegroundColor,
        Func<float, float, InkEyedropperSampleSource, bool, RgbColor?> samplePixel,
        Action<RgbColor> applyForegroundColor,
        Action<string> notifyHiddenLayer,
        Action<RgbColor?, RgbColor?, string?> updateLoupe)
    {
        if (!IsActive || IsSampling) return false;

        IsSampling = true;
        try
        {
            string? badgeText = isEditingMask
                ? "蒙版"
                : (sampleSource == InkEyedropperSampleSource.CurrentLayer ? "当前图层" : null);

            bool hiddenCurrentLayer = !isEditingMask
                && sampleSource == InkEyedropperSampleSource.CurrentLayer
                && !isActiveLayerEffectivelyVisible;

            if (hiddenCurrentLayer)
            {
                if (!ShowedHiddenToast)
                {
                    ShowedHiddenToast = true;
                    notifyHiddenLayer("当前图层已隐藏");
                }
                LastSampledColor = null;
                if (IsActive)
                {
                    updateLoupe(PreviousColor, null, badgeText);
                }
                return true;
            }

            int ix = (int)Math.Floor(docX);
            int iy = (int)Math.Floor(docY);
            if (forceSample || LastDocPixel != (ix, iy))
            {
                LastDocPixel = (ix, iy);
                RgbColor? sampled = samplePixel((float)docX, (float)docY, sampleSource, isEditingMask);
                if (sampled is { } c)
                {
                    LastSampledColor = c;
                    DidSample = true;
                    RgbColor effectiveColor = isEditingMask ? c.Grayscale : c;
                    if (isTransparentForeground || currentForegroundColor != effectiveColor)
                    {
                        applyForegroundColor(c);
                    }
                }
                else
                {
                    // Transparent hit: non-destructive (preserves previous FG / transparent state)
                    LastSampledColor = null;
                }
            }

            if (IsActive)
            {
                updateLoupe(PreviousColor, LastSampledColor, badgeText);
            }
            return true;
        }
        finally
        {
            IsSampling = false;
        }
    }

    public bool Finish(
        double docX,
        double docY,
        bool isEditingMask,
        InkEyedropperSampleSource sampleSource,
        bool isActiveLayerEffectivelyVisible,
        bool isTransparentForeground,
        RgbColor currentForegroundColor,
        Func<float, float, InkEyedropperSampleSource, bool, RgbColor?> samplePixel,
        Action<RgbColor> applyForegroundColor,
        Action<string> notifyHiddenLayer,
        Action<RgbColor?, RgbColor?, string?> updateLoupe,
        Action hideLoupe)
    {
        if (!IsActive) return false;

        Sample(
            docX,
            docY,
            forceSample: false,
            isEditingMask,
            sampleSource,
            isActiveLayerEffectivelyVisible,
            isTransparentForeground,
            currentForegroundColor,
            samplePixel,
            applyForegroundColor,
            notifyHiddenLayer,
            updateLoupe);

        bool didSample = DidSample;
        Reset(hideLoupe);
        return didSample;
    }

    public void Reset(Action? hideLoupe = null)
    {
        IsActive = false;
        PreviousColor = null;
        LastSampledColor = null;
        DidSample = false;
        LastDocPixel = null;
        ShowedHiddenToast = false;
        hideLoupe?.Invoke();
    }
}
