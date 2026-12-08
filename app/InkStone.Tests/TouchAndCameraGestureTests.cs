using System;
using System.Collections.Generic;
using InkStone.App.Models.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace InkStone.Tests;

[TestClass]
public sealed class TouchAndCameraGestureTests
{
    private const double Eps = 1e-6;

    [TestMethod]
    public void ApplyGesture_PinsBothTouchFingersAcrossAllFlipModes()
    {
        var flipCases = new[]
        {
            (false, false),
            (true, false),
            (false, true),
            (true, true),
        };

        foreach (var (flipH, flipV) in flipCases)
        {
            var initial = new CanvasCameraState(
                OffsetX: 180.0,
                OffsetY: 95.0,
                Zoom: 1.75,
                Rotation: 0.42,
                FlippedH: flipH,
                FlippedV: flipV);

            // Two fingers placed away from the viewport center.
            (double X, double Y) p1 = (240.0, 170.0);
            (double X, double Y) p2 = (390.0, 260.0);

            // Simultaneously pan, pinch-zoom, and rotate both fingers.
            (double X, double Y) q1 = (310.0, 220.0);
            (double X, double Y) q2 = (560.0, 150.0);

            var doc1 = CanvasCameraTransform.ViewToDoc(initial, p1.X, p1.Y);
            var doc2 = CanvasCameraTransform.ViewToDoc(initial, p2.X, p2.Y);

            double beforeX = (p1.X + p2.X) * 0.5;
            double beforeY = (p1.Y + p2.Y) * 0.5;
            double afterX = (q1.X + q2.X) * 0.5;
            double afterY = (q1.Y + q2.Y) * 0.5;

            double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
            double nx = q2.X - q1.X, ny = q2.Y - q1.Y;
            double scale = double.Hypot(nx, ny) / double.Hypot(dx, dy);
            double rotation = Math.Atan2(dx * ny - dy * nx, dx * nx + dy * ny);

            var next = CanvasCameraTransform.ApplyGesture(
                initial, beforeX, beforeY, afterX, afterY, scale, rotation);

            var mapped1 = CanvasCameraTransform.DocToView(next, doc1.X, doc1.Y);
            var mapped2 = CanvasCameraTransform.DocToView(next, doc2.X, doc2.Y);

            Assert.AreEqual(q1.X, mapped1.X, Eps, $"Finger 1 X drifted for flip=({flipH},{flipV}).");
            Assert.AreEqual(q1.Y, mapped1.Y, Eps, $"Finger 1 Y drifted for flip=({flipH},{flipV}).");
            Assert.AreEqual(q2.X, mapped2.X, Eps, $"Finger 2 X drifted for flip=({flipH},{flipV}).");
            Assert.AreEqual(q2.Y, mapped2.Y, Eps, $"Finger 2 Y drifted for flip=({flipH},{flipV}).");
        }
    }

    [TestMethod]
    public void ApplyGesture_AtZoomLimit_StillPansAndRotatesAroundFingerMidpoint()
    {
        var initial = new CanvasCameraState(
            OffsetX: 300.0,
            OffsetY: 200.0,
            Zoom: CanvasCameraTransform.MaxZoom,
            Rotation: 0.25,
            FlippedH: false,
            FlippedV: false);

        double beforeX = 120.0, beforeY = 140.0;
        double afterX = 165.0, afterY = 190.0;
        double deltaRot = 0.55;
        var docAnchor = CanvasCameraTransform.ViewToDoc(initial, beforeX, beforeY);

        var next = CanvasCameraTransform.ApplyGesture(
            initial, beforeX, beforeY, afterX, afterY, scale: 1.5, screenRotation: deltaRot);

        Assert.AreEqual(CanvasCameraTransform.MaxZoom, next.Zoom, Eps);
        Assert.AreEqual(initial.Rotation + deltaRot, next.Rotation, Eps);
        var mapped = CanvasCameraTransform.DocToView(next, docAnchor.X, docAnchor.Y);
        Assert.AreEqual(afterX, mapped.X, Eps);
        Assert.AreEqual(afterY, mapped.Y, Eps);
    }

    [TestMethod]
    public void SetScreenRotation_WithViewCenterAnchor_KeepsViewportCenterLockedForRDrag()
    {
        var initial = new CanvasCameraState(
            OffsetX: 120.0,
            OffsetY: 80.0,
            Zoom: 2.0,
            Rotation: 0.1,
            FlippedH: true,
            FlippedV: false);

        double viewCenterX = 640.0;
        double viewCenterY = 360.0;
        var centerDocBefore = CanvasCameraTransform.ViewToDoc(initial, viewCenterX, viewCenterY);

        var rotated = CanvasCameraTransform.SetScreenRotation(initial, 1.05, viewCenterX, viewCenterY);
        var centerViewAfter = CanvasCameraTransform.DocToView(rotated, centerDocBefore.X, centerDocBefore.Y);

        Assert.AreEqual(1.05, CanvasCameraTransform.ScreenRotation(rotated), Eps);
        Assert.AreEqual(viewCenterX, centerViewAfter.X, Eps);
        Assert.AreEqual(viewCenterY, centerViewAfter.Y, Eps);
    }

    [TestMethod]
    public void TouchpadGestureCore_AllowsFreeSimultaneousPanZoomAndRotateAfterRotationStarts()
    {
        var activeEvents = new List<bool>();
        var core = new TouchpadGestureCore(activeEvents.Add);
        nint dev = 42;
        (double X, double Y) anchor = (320.0, 210.0);

        // Baseline frame: two fingers 20 mm (2000 himetric) apart centered at (4000, 3000).
        Assert.IsFalse(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 3000, 3000),
            new TouchpadFinger(2, 5000, 3000),
            () => anchor,
            () => false,
            out _));
        Assert.IsTrue(core.IsTrackingCanvasGesture);
        CollectionAssert.AreEqual(new[] { true }, activeEvents);

        // Step 1: Pure rotation by +30 degrees first (regression: must NOT lock out pan or zoom next).
        double angle1 = Math.PI / 6.0;
        double r1 = 1000.0;
        Assert.IsTrue(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 4000 - r1 * Math.Cos(angle1), 3000 - r1 * Math.Sin(angle1)),
            new TouchpadFinger(2, 4000 + r1 * Math.Cos(angle1), 3000 + r1 * Math.Sin(angle1)),
            () => anchor,
            () => false,
            out var rotDelta));

        Assert.AreEqual(anchor.X, rotDelta.AnchorX, Eps);
        Assert.AreEqual(anchor.Y, rotDelta.AnchorY, Eps);
        Assert.AreEqual(0.0, rotDelta.PanX, Eps);
        Assert.AreEqual(0.0, rotDelta.PanY, Eps);
        Assert.AreEqual(1.0, rotDelta.Scale, Eps);
        Assert.AreEqual(angle1, rotDelta.Rotation, Eps);

        // Step 2: Without lifting fingers, simultaneously pan (+800, -400 himetric), zoom (1.5x), and rotate (+45 deg).
        double angle2 = angle1 + Math.PI / 4.0;
        double r2 = 1500.0;
        double midX2 = 4800.0;
        double midY2 = 2600.0;
        Assert.IsTrue(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(2, midX2 + r2 * Math.Cos(angle2), midY2 + r2 * Math.Sin(angle2)), // reversed id order
            new TouchpadFinger(1, midX2 - r2 * Math.Cos(angle2), midY2 - r2 * Math.Sin(angle2)),
            () => anchor,
            () => false,
            out var comboDelta));

        Assert.AreEqual(anchor.X, comboDelta.AnchorX, Eps);
        Assert.AreEqual(anchor.Y, comboDelta.AnchorY, Eps);
        Assert.AreEqual(800.0 * TouchpadGestureCore.PanDipsPerHimetric, comboDelta.PanX, Eps);
        Assert.AreEqual(-400.0 * TouchpadGestureCore.PanDipsPerHimetric, comboDelta.PanY, Eps);
        Assert.AreEqual(1.5, comboDelta.Scale, Eps);
        Assert.AreEqual(Math.PI / 4.0, comboDelta.Rotation, Eps);

        // Finger lift clears tracking and notifies override end.
        Assert.IsFalse(core.ProcessContacts(dev, 0, default, default, () => anchor, () => false, out _));
        Assert.IsFalse(core.IsTrackingCanvasGesture);
        CollectionAssert.AreEqual(new[] { true, false }, activeEvents);
    }

    [TestMethod]
    public void TouchpadGestureCore_PathIndependence_ReturnsToExactStartingCamera()
    {
        var core = new TouchpadGestureCore();
        nint dev = 7;
        (double X, double Y) anchor = (250.0, 180.0);

        var startCam = new CanvasCameraState(100.0, 50.0, 1.25, 0.3, FlippedH: false, FlippedV: false);
        var cam = startCam;

        var frames = new[]
        {
            (new TouchpadFinger(1, 2000, 2000), new TouchpadFinger(2, 4000, 2000)),
            (new TouchpadFinger(1, 2600, 1500), new TouchpadFinger(2, 5200, 3100)),
            (new TouchpadFinger(1, 1800, 3200), new TouchpadFinger(2, 4400, 1200)),
            (new TouchpadFinger(1, 2000, 2000), new TouchpadFinger(2, 4000, 2000)), // exact return
        };

        foreach (var (a, b) in frames)
        {
            if (core.ProcessContacts(dev, 2, a, b, () => anchor, () => false, out var delta))
            {
                cam = CanvasCameraTransform.ApplyGesture(
                    cam,
                    delta.AnchorX,
                    delta.AnchorY,
                    delta.AnchorX + delta.PanX,
                    delta.AnchorY + delta.PanY,
                    delta.Scale,
                    delta.Rotation);
            }
        }

        Assert.AreEqual(startCam.Zoom, cam.Zoom, Eps);
        Assert.AreEqual(startCam.Rotation, cam.Rotation, Eps);
    }

    [TestMethod]
    public void TouchpadGestureCore_RespectsReversedScrollDirectionWithoutAffectingZoomOrRotation()
    {
        var core = new TouchpadGestureCore();
        nint dev = 11;
        (double X, double Y) anchor = (400.0, 300.0);

        Assert.IsFalse(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 2000, 2000),
            new TouchpadFinger(2, 4000, 2000),
            () => anchor,
            () => true, // reversed scroll direction
            out _));

        // Midpoint shifts (+400, +600), distance doubles (2000 -> 4000), rotated +90 deg clockwise.
        Assert.IsTrue(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 3400, 600),
            new TouchpadFinger(2, 3400, 4600),
            () => anchor,
            () => true,
            out var delta));

        Assert.AreEqual(-400.0 * TouchpadGestureCore.PanDipsPerHimetric, delta.PanX, Eps);
        Assert.AreEqual(-600.0 * TouchpadGestureCore.PanDipsPerHimetric, delta.PanY, Eps);
        Assert.AreEqual(2.0, delta.Scale, Eps);
        Assert.AreEqual(Math.PI / 2.0, delta.Rotation, Eps);
    }

    [TestMethod]
    public void TouchpadGestureCore_SuppressesThreeFingerWindDownAndOffCanvasGestures()
    {
        var activeEvents = new List<bool>();
        var core = new TouchpadGestureCore(activeEvents.Add);
        nint dev = 5;

        // 3 fingers down -> subsequent 2-finger wind-down must be ignored until < 2 fingers remain.
        Assert.IsFalse(core.ProcessContacts(dev, 3, default, default, () => (100, 100), () => false, out _));
        Assert.IsFalse(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 1000, 1000),
            new TouchpadFinger(2, 3000, 1000),
            () => (100, 100),
            () => false,
            out _));
        Assert.IsFalse(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 1500, 1500),
            new TouchpadFinger(2, 4000, 2000),
            () => (100, 100),
            () => false,
            out _));
        Assert.AreEqual(0, activeEvents.Count);

        // Lifting below 2 clears suppression; cursor outside canvas (null anchor) stays inactive.
        Assert.IsFalse(core.ProcessContacts(dev, 0, default, default, () => null, () => false, out _));
        Assert.IsFalse(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 1000, 1000),
            new TouchpadFinger(2, 3000, 1000),
            () => null,
            () => false,
            out _));
        Assert.IsFalse(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 1500, 1500),
            new TouchpadFinger(2, 4000, 2000),
            () => null,
            () => false,
            out _));
        Assert.IsFalse(core.IsTrackingCanvasGesture);
        Assert.AreEqual(0, activeEvents.Count);
    }

    [TestMethod]
    public void TouchpadGestureCore_CoincidentFingersStillPanSafelyAndRebaseAxis()
    {
        var core = new TouchpadGestureCore();
        nint dev = 9;
        (double X, double Y) anchor = (300.0, 300.0);

        // Start very close (< 2 mm)
        Assert.IsFalse(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 2000, 2000),
            new TouchpadFinger(2, 2050, 2000),
            () => anchor,
            () => false,
            out _));

        // Move while still < 2 mm: midpoint pans, scale stays 1, rotation stays 0 (no NaN/spike).
        Assert.IsTrue(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 2400, 2200),
            new TouchpadFinger(2, 2450, 2250),
            () => anchor,
            () => false,
            out var panOnly));

        Assert.AreEqual(400.0 * TouchpadGestureCore.PanDipsPerHimetric, panOnly.PanX, Eps);
        Assert.AreEqual(225.0 * TouchpadGestureCore.PanDipsPerHimetric, panOnly.PanY, Eps);
        Assert.AreEqual(1.0, panOnly.Scale, Eps);
        Assert.AreEqual(0.0, panOnly.Rotation, Eps);

        // Separate past 2 mm: establishes fresh axis without artificial jump, then scales smoothly next frame.
        Assert.IsTrue(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 2000, 2200),
            new TouchpadFinger(2, 3000, 2200),
            () => anchor,
            () => false,
            out var rebaseFrame));
        Assert.AreEqual(1.0, rebaseFrame.Scale, Eps);
        Assert.AreEqual(0.0, rebaseFrame.Rotation, Eps);

        Assert.IsTrue(core.ProcessContacts(
            dev, 2,
            new TouchpadFinger(1, 1500, 2200),
            new TouchpadFinger(2, 3500, 2200),
            () => anchor,
            () => false,
            out var nextFrame));
        Assert.AreEqual(2.0, nextFrame.Scale, Eps);
        Assert.AreEqual(0.0, nextFrame.Rotation, Eps);
    }
}
