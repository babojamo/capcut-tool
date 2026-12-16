using NarravoStudio.Application;
using NarravoStudio.Domain;
using OpenCvSharp;

namespace NarravoStudio.MediaEngine;

/// <summary>Local frontal-face tracker. It resets each shot and returns a neutral low-confidence fallback when faces are absent.</summary>
public sealed class FaceCropTracker(string cascadePath)
{
    public sealed record Sample(long SourceMs, double X, double Y, double AreaFraction);
    const double MinimumConfidence = .6;

    public bool IsAvailable
    {
        get
        {
            if (!File.Exists(cascadePath)) return false;
            try
            {
                using var detector = new CascadeClassifier(cascadePath);
                return !detector.Empty();
            }
            catch (Exception ex) when (ex is OpenCVException or DllNotFoundException or BadImageFormatException or TypeInitializationException)
            { return false; }
        }
    }

    public static CropAnchor TrackShot(string sceneId, IEnumerable<Sample> samples)
    {
        var ordered = samples.OrderBy(s => s.SourceMs).Where(s => double.IsFinite(s.X) && double.IsFinite(s.Y) &&
            s.X is >= 0 and <= 1 && s.Y is >= 0 and <= 1 && double.IsFinite(s.AreaFraction) && s.AreaFraction > 0).ToArray();
        if (ordered.Length == 0) return new CropAnchor(sceneId, .5, .5, 0);
        var x = ordered[0].X;
        var y = ordered[0].Y;
        double weightedX = 0, weightedY = 0, weightSum = 0, confidence = 0;
        var track = new List<CropKeyframe>(ordered.Length);
        foreach (var sample in ordered)
        {
            if (sample != ordered[0])
            {
                x = .65 * x + .35 * sample.X;
                y = .65 * y + .35 * sample.Y;
            }
            var weight = Math.Clamp(Math.Sqrt(sample.AreaFraction), .02, .5);
            weightedX += x * weight;
            weightedY += y * weight;
            weightSum += weight;
            var sampleConfidence = Math.Clamp(.54 + Math.Sqrt(sample.AreaFraction) * 1.2, .54, .94);
            confidence += sampleConfidence;
            track.Add(new CropKeyframe(sample.SourceMs, x, y, sampleConfidence));
        }
        var score = confidence / ordered.Length;
        return new CropAnchor(sceneId, weightedX / weightSum, weightedY / weightSum,
            score >= MinimumConfidence ? score : 0, score >= MinimumConfidence ? track.ToArray() : []);
    }

    public Task<CropAnchor[]> AnalyzeAsync(string evidenceDirectory, Scene[] scenes, double targetAspect, CancellationToken ct) =>
        Task.Run(() => Analyze(evidenceDirectory, scenes, targetAspect, ct), ct);

    CropAnchor[] Analyze(string evidenceDirectory, Scene[] scenes, double targetAspect, CancellationToken ct)
    {
        if (!IsAvailable || !double.IsFinite(targetAspect) || targetAspect <= 0) return [];
        using var faceDetector = new CascadeClassifier(cascadePath);
        if (faceDetector.Empty()) return [];
        using var peopleDetector = new HOGDescriptor();
        peopleDetector.SetSVMDetector(HOGDescriptor.GetDefaultPeopleDetector());
        var output = new List<CropAnchor>(scenes.Length);
        foreach (var scene in scenes)
        {
            ct.ThrowIfCancellationRequested();
            var samples = new List<Sample>();
            double? previousX = null, previousY = null;
            foreach (var frame in scene.Frames.OrderBy(f => f.SourceMs))
            {
                ct.ThrowIfCancellationRequested();
                var path = Artifacts.Under(evidenceDirectory, frame.RelativePath);
                if (!File.Exists(path)) continue;
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length is < 8 or > 2_000_000) continue;
                using var gray = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
                if (gray.Empty()) continue;
                var faces = faceDetector.DetectMultiScale(gray, 1.1, 4, HaarDetectionTypes.ScaleImage, new Size(24, 24));
                var subjects = faces.Length > 0 ? faces : peopleDetector.DetectMultiScale(gray, 0, new Size(8, 8), new Size(), 1.05, 2);
                if (subjects.Length == 0) continue;
                var chosen = subjects.OrderByDescending(face =>
                {
                    var x = (face.X + face.Width / 2d) / gray.Width;
                    var y = (face.Y + face.Height / 2d) / gray.Height;
                    var area = face.Width * (double)face.Height / (gray.Width * (double)gray.Height);
                    var distance = previousX is { } px && previousY is { } py ? Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py)) : 0;
                    return Math.Sqrt(area) - distance * .45;
                }).First();
                var sourceAspect = gray.Width / (double)gray.Height;
                var visibleCropWidth = sourceAspect > targetAspect ? targetAspect / sourceAspect : 1;
                var maxArea = chosen.Width * (double)chosen.Height;
                var group = subjects.Where(rect => rect.Width * (double)rect.Height >= maxArea * .45)
                    .Select(rect => new { Rect = rect, X = (rect.X + rect.Width / 2d) / gray.Width,
                        Y = (rect.Y + rect.Height / 2d) / gray.Height, Area = rect.Width * (double)rect.Height })
                    .OrderByDescending(s => s.Area)
                    .Take(3).ToArray();
                var groupFits = group.Length > 1 && group.Max(s => s.X) - group.Min(s => s.X) <= visibleCropWidth * .72;
                var centerX = groupFits
                    ? group.Sum(s => s.X * Math.Sqrt(s.Area)) / group.Sum(s => Math.Sqrt(s.Area))
                    : (chosen.X + chosen.Width / 2d) / gray.Width;
                var centerY = groupFits
                    ? group.Sum(s => s.Y * Math.Sqrt(s.Area)) / group.Sum(s => Math.Sqrt(s.Area))
                    : (chosen.Y + chosen.Height / 2d) / gray.Height;
                previousX = centerX;
                previousY = centerY;
                double cropX = .5, cropY = .5;
                if (sourceAspect > targetAspect)
                {
                    var visibleWidth = targetAspect / sourceAspect;
                    cropX = visibleWidth >= 1 ? .5 : Math.Clamp((centerX - visibleWidth / 2) / (1 - visibleWidth), 0, 1);
                }
                else
                {
                    var visibleHeight = sourceAspect / targetAspect;
                    cropY = visibleHeight >= 1 ? .5 : Math.Clamp((centerY - visibleHeight / 2) / (1 - visibleHeight), 0, 1);
                }
                var subjectArea = groupFits
                    ? Math.Min(1, (group.Max(s => s.Rect.Right) - group.Min(s => s.Rect.Left)) *
                        (double)(group.Max(s => s.Rect.Bottom) - group.Min(s => s.Rect.Top)) / (gray.Width * (double)gray.Height))
                    : chosen.Width * (double)chosen.Height / (gray.Width * (double)gray.Height);
                samples.Add(new Sample(frame.SourceMs, cropX, cropY, subjectArea));
            }
            // Each scene is one shot. Tracking is reset at the boundary rather than carrying identity across cuts.
            output.Add(TrackShot(scene.SceneId, samples));
        }
        return output.ToArray();
    }
}
