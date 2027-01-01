using System.Numerics;
using GalForge.Core.Media;
using GalForge.Core.Studio;

namespace GalForge.Studio;

/// <summary>Finds a translation from overlay coordinates into base-image coordinates.</summary>
public static class AlphaEdgeAutoAligner
{
    private readonly record struct Peak(int X, int Y, double Score, double Ncc);
    private readonly record struct Edge(int X, int Y, Vector4 Dx, Vector4 Dy, float Energy);

    /// <summary>
    /// Searches the inclusive square around the origin. Confidence describes support
    /// for a unique match, not the probability of a correct placement.
    /// </summary>
    public static AutoAlignResult Align(DecodedImage baseImage, DecodedImage overlayImage, int maxSearchRadius = 128)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxSearchRadius);
        if (!SpriteGeometry.Fits(baseImage.Width, baseImage.Height) ||
            !SpriteGeometry.Fits(overlayImage.Width, overlayImage.Height))
            return Uncertain("Image exceeds the alignment budget.");

        int radius = Math.Min(maxSearchRadius, Math.Max(Math.Max(baseImage.Width, baseImage.Height),
            Math.Max(overlayImage.Width, overlayImage.Height)));
        return AlignInWindow(baseImage, overlayImage, -radius, radius, -radius, radius);
    }

    /// <summary>
    /// Searches an inclusive offset rectangle from overlay coordinates into base-image coordinates.
    /// </summary>
    public static AutoAlignResult AlignInWindow(
        DecodedImage baseImage, DecodedImage overlayImage,
        int minX, int maxX, int minY, int maxY)
    {
        if (minX > maxX) (minX, maxX) = (maxX, minX);
        if (minY > maxY) (minY, maxY) = (maxY, minY);
        if (!SpriteGeometry.Fits(baseImage.Width, baseImage.Height) ||
            !SpriteGeometry.Fits(overlayImage.Width, overlayImage.Height))
            return Uncertain("Image exceeds the alignment budget.");

        var levels = new Stack<(Plane Base, Plane Overlay, int MinX, int MaxX, int MinY, int MaxY)>();
        var basis = new Plane(baseImage);
        var overlay = new Plane(overlayImage);
        int curMinX = minX, curMaxX = maxX, curMinY = minY, curMaxY = maxY;
        while (true)
        {
            levels.Push((basis, overlay, curMinX, curMaxX, curMinY, curMaxY));
            int span = Math.Max(curMaxX - curMinX, curMaxY - curMinY);
            if (span <= 16 || Math.Min(Math.Min(basis.Width, basis.Height), Math.Min(overlay.Width, overlay.Height)) < 20)
                break;
            basis = basis.Half();
            overlay = overlay.Half();
            curMinX = FloorDiv2(curMinX);
            curMaxX = CeilDiv2(curMaxX);
            curMinY = FloorDiv2(curMinY);
            curMaxY = CeilDiv2(curMaxY);
        }

        // Keep competing peaks through refinement. A decimation can erase a periodic
        // pattern completely, in which case restart at the next finer level.
        List<Peak> peaks = [];
        while (levels.TryPop(out var level))
        {
            var edges = level.Overlay.SampleEdges();
            if (edges.Length < 6 || !level.Base.HasEdges())
            {
                peaks.Clear();
                continue;
            }
            peaks = Search(level.Base, level.Overlay, level.MinX, level.MaxX, level.MinY, level.MaxY, edges, peaks);
        }
        if (peaks.Count == 0) return Uncertain("Flat or transparent image, or insufficient overlapping edge energy.");

        var best = peaks[0];
        if (best.Score < .60) return Uncertain("Weak edge correlation.", best);
        // A repeating tile may be clipped at the image boundary. Compare its actual
        // correlation too, before the coverage penalty used for ranking.
        if (peaks.Skip(1).Any(p => best.Score - p.Score < .035 || best.Ncc - p.Ncc < .015))
            return Uncertain("Several translations have near-equal edge correlation.", best);
        return new(best.X, best.Y, best.Score, false, "Unique edge correlation peak.");
    }

    private static int FloorDiv2(int value) => value >= 0 ? value / 2 : (value - 1) / 2;
    private static int CeilDiv2(int value) => value >= 0 ? (value + 1) / 2 : value / 2;

    private static AutoAlignResult Uncertain(string note, Peak peak = default) =>
        new(peak.X, peak.Y, 0, true, note);

    private static List<Peak> Search(
        Plane basis, Plane overlay, int wMinX, int wMaxX, int wMinY, int wMaxY, Edge[] edges, List<Peak> previous)
    {
        int minX = Math.Max(wMinX, 2 - overlay.Width), maxX = Math.Min(wMaxX, basis.Width - 2);
        int minY = Math.Max(wMinY, 2 - overlay.Height), maxY = Math.Min(wMaxY, basis.Height - 2);
        if (minX > maxX || minY > maxY) return [];
        double total = edges.Sum(e => (double)e.Energy);
        var best = new PriorityQueue<Peak, double>();
        var visited = new HashSet<(int, int)>();

        void Consider(int dx, int dy)
        {
            if (visited.Count > 0 && !visited.Add((dx, dy))) return;
            var peak = Correlation(basis, edges, total, dx, dy);
            if (peak.Score <= 0) return;
            if (best.Count < 48) best.Enqueue(peak, peak.Score);
            else best.EnqueueDequeue(peak, peak.Score);
        }

        if (previous.Count == 0)
        {
            // Keep the coarsest scan bounded even when a tiny patch is matched on a tall sprite.
            int step = 1;
            long spanX = (long)maxX - minX + 1;
            long spanY = (long)maxY - minY + 1;
            while (((spanX + step - 1) / step) * ((spanY + step - 1) / step) > 4096) step *= 2;
            for (int y = minY; y <= maxY; y += step)
            for (int x = minX; x <= maxX; x += step) Consider(x, y);

            while (step > 1)
            {
                var seeds = best.UnorderedItems.Select(item => item.Element).OrderByDescending(p => p.Score).ToList();
                if (seeds.Count == 0) break;
                int nextStep = step / 2;
                int reach = step;
                best.Clear();
                foreach (var seed in seeds)
                for (int y = Math.Max(minY, seed.Y - reach); y <= Math.Min(maxY, seed.Y + reach); y += nextStep)
                for (int x = Math.Max(minX, seed.X - reach); x <= Math.Min(maxX, seed.X + reach); x += nextStep)
                {
                    if (visited.Add((x, y)))
                    {
                        var peak = Correlation(basis, edges, total, x, y);
                        if (peak.Score <= 0) continue;
                        if (best.Count < 48) best.Enqueue(peak, peak.Score);
                        else best.EnqueueDequeue(peak, peak.Score);
                    }
                }
                step = nextStep;
            }
        }
        else
        {
            foreach (var peak in previous)
            for (int y = Math.Max(minY, peak.Y * 2 - 2); y <= Math.Min(maxY, peak.Y * 2 + 2); y++)
            for (int x = Math.Max(minX, peak.X * 2 - 2); x <= Math.Min(maxX, peak.X * 2 + 2); x++)
            {
                if (!visited.Add((x, y))) continue;
                var candidate = Correlation(basis, edges, total, x, y);
                if (candidate.Score <= 0) continue;
                if (best.Count < 48) best.Enqueue(candidate, candidate.Score);
                else best.EnqueueDequeue(candidate, candidate.Score);
            }
        }
        return best.UnorderedItems.Select(item => item.Element).OrderByDescending(p => p.Score).ToList();
    }

    // Normalized cross-correlation of signed horizontal and vertical gradients.
    // Penalize partial matches so a coincident edge in a tiny overlap cannot win.
    private static Peak Correlation(Plane basis, Edge[] edges, double total, int dx, int dy)
    {
        double dot = 0, source = 0, target = 0;
        int count = 0;
        foreach (ref readonly var e in edges.AsSpan())
        {
            int x = e.X + dx, y = e.Y + dy;
            if ((uint)x >= basis.Width - 1 || (uint)y >= basis.Height - 1) continue;
            var b = basis.Gradient(x, y);
            dot += Vector4.Dot(b.Dx, e.Dx) + Vector4.Dot(b.Dy, e.Dy);
            source += e.Energy;
            target += b.Energy;
            if (b.Energy >= 16) count++;
        }
        if (count < 6 || source < total * .35 || target < 96 || dot <= 0) return default;
        double ncc = Math.Min(1, dot / Math.Sqrt(source * target));
        return new(dx, dy, ncc * Math.Pow(source / total, .2), ncc);
    }

    private sealed class Plane
    {
        private readonly byte[] pixels;
        private readonly int stride;
        private readonly bool premultiplied;
        public int Width { get; }
        public int Height { get; }

        public Plane(DecodedImage image)
        {
            Width = image.Width;
            Height = image.Height;
            pixels = image.Pixels;
            stride = image.Stride;
        }

        private Plane(int width, int height)
        {
            Width = width;
            Height = height;
            stride = width * 4;
            pixels = new byte[checked(stride * height)];
            premultiplied = true;
        }

        private Vector4 Pixel(int i)
        {
            float a = pixels[i + 3];
            float factor = premultiplied ? 1 : a / 255;
            return new(pixels[i] * factor, pixels[i + 1] * factor, pixels[i + 2] * factor, a);
        }

        public Plane Half()
        {
            var result = new Plane(Width / 2, Height / 2);
            for (int y = 0; y < result.Height; y++)
            for (int x = 0; x < result.Width; x++)
            {
                int i = 2 * y * stride + 8 * x;
                var average = (Pixel(i) + Pixel(i + 4) + Pixel(i + stride) + Pixel(i + stride + 4)) * .25f;
                for (int c = 0; c < 4; c++)
                    result.pixels[y * result.stride + 4 * x + c] = (byte)(average[c] + .5f);
            }
            return result;
        }

        public Edge Gradient(int x, int y)
        {
            int i = y * stride + 4 * x;
            var center = Pixel(i);
            var dx = Pixel(i + 4) - center;
            var dy = Pixel(i + stride) - center;
            return new(x, y, dx, dy, dx.LengthSquared() + dy.LengthSquared());
        }

        public bool HasEdges()
        {
            int count = 0;
            for (int y = 0; y < Height - 1; y++)
            for (int x = 0; x < Width - 1; x++)
                if (Gradient(x, y).Energy >= 16 && ++count >= 6) return true;
            return false;
        }

        public Edge[] SampleEdges()
        {
            // A deterministic reservoir bounds work per candidate without aliasing
            // regular textures or dropping sparse edges on transparent canvases.
            const int capacity = 2048;
            var sample = new List<Edge>(capacity);
            var random = new Random(42);
            int seen = 0;
            for (int y = 0; y < Height - 1; y++)
            for (int x = 0; x < Width - 1; x++)
            {
                var edge = Gradient(x, y);
                if (edge.Energy < 16) continue;
                seen++;
                if (sample.Count < capacity) sample.Add(edge);
                else
                {
                    int index = random.Next(seen);
                    if (index < capacity) sample[index] = edge;
                }
            }
            return sample.ToArray();
        }
    }
}
