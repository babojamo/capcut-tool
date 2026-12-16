using System;
using System.IO;
using NarravoStudio.Domain;
using NarravoStudio.MediaEngine;
using OpenCvSharp;
using Xunit;

namespace NarravoStudio.WindowsTests;

public sealed class OpenCvTrackerTests
{
    [Fact]
    public async Task NativeCascadeLoadsLocallyAndFallsBackForNoFaceShot()
    {
        var model = Path.Combine(AppContext.BaseDirectory, "Models", "haarcascade_frontalface_alt2.xml");
        Assert.True(File.Exists(model), "The pinned face model should be shipped beside the desktop app and test host.");
        var root = Path.Combine(Path.GetTempPath(), "NarravoFaceCrop-" + Guid.NewGuid().ToString("N"));
        var framePath = Path.Combine(root, "frames", "blank.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(framePath)!);
        try
        {
            using var blank = new Mat(240, 320, MatType.CV_8UC1, Scalar.All(0));
            Cv2.ImEncode(".jpg", blank, out var jpeg);
            await File.WriteAllBytesAsync(framePath, jpeg);
            var scene = new Scene("shot-1", 0, 1000,
                [new Frame("frame-1", 500, "frames/blank.jpg", "test")], []);
            var tracker = new FaceCropTracker(model);
            var result = Assert.Single(await tracker.AnalyzeAsync(root, [scene], 9d / 16, default));
            Assert.Equal("shot-1", result.SceneId);
            Assert.Equal(0, result.Confidence);
            Assert.Equal(.5, result.X);
            Assert.Equal(.5, result.Y);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void FaceTrackSmoothsMovementAndResetsAtShotBoundary()
    {
        var firstShot = FaceCropTracker.TrackShot("shot-a",
        [
            new FaceCropTracker.Sample(0, .2, .5, .1),
            new FaceCropTracker.Sample(1000, .8, .5, .1),
            new FaceCropTracker.Sample(2000, .8, .5, .1)
        ]);
        var secondShot = FaceCropTracker.TrackShot("shot-b", [new FaceCropTracker.Sample(2100, .9, .5, .1)]);
        Assert.InRange(firstShot.X, .2, .8);
        Assert.True(firstShot.X < .8);
        Assert.Equal(.9, secondShot.X);
        Assert.Equal("shot-b", secondShot.SceneId);
        Assert.True(firstShot.Confidence >= .6);
    }

    [Fact]
    public void LowConfidenceDetectionUsesNeutralFallback()
    {
        var result = FaceCropTracker.TrackShot("shot", [new FaceCropTracker.Sample(1, .2, .8, .0001)]);
        Assert.Equal(0, result.Confidence);
    }
}
