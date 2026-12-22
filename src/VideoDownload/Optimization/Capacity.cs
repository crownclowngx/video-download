namespace VideoDownload.Optimization;

public record TrialSample(Clip Source, Recipe Settings, string EngineKey, double Duration, long VideoBytes, double Speed)
{
    public bool Matches(Clip file, Recipe recipe, string key) =>
        EngineKey == key && Source.Width == file.Width && Source.Height == file.Height &&
        Settings.Mode == recipe.Mode && Settings.Scale == recipe.Scale && Settings.Quality == recipe.Quality &&
        Settings.Device == recipe.Device && Settings.Hevc == recipe.Hevc && Settings.Hardware == recipe.Hardware &&
        Duration > 0 && Source.Fps > 0 && file.Fps > 0;
}

public static class Capacity
{
    public const long Margin = 512L << 20;
    public static bool Large(Clip file, Recipe recipe) =>
        Math.Max(file.Width, file.Height) * (long)recipe.Scale > 3840 ||
        Math.Min(file.Width, file.Height) * (long)recipe.Scale > 2160;

    // 试片记录的是纯视频体积。包含音频时另计音轨和封装余量，未试片时按像素帧数估算。
    public static long Estimate(Clip file, Recipe r, string key, TrialSample? sample = null)
    {
        double frames = file.Seconds * (file.Fps > 0 ? file.Fps : 30);
        double video = sample != null && sample.Matches(file, r, key)
            ? sample.VideoBytes * frames / (sample.Duration * sample.Source.Fps)
            : Math.Max(file.Bytes, frames * file.Width * file.Height * r.Scale * r.Scale *
                (r.Quality switch { 1 => .032, 2 => .010, _ => .018 }));
        return checked((long)Math.Ceiling((video + file.AudioTracks * 32000d * file.Seconds) * 1.1 + 65536));
    }

    public static long Peak(IEnumerable<long> sizes)
    {
        long total = 0, largest = 0;
        foreach (long size in sizes)
        {
            total = checked(total + size);
            largest = Math.Max(largest, size);
        }
        return checked(total + largest + Margin);
    }

    public static void Check(long available, long needed, string root)
    {
        if (available < needed)
            throw new EnvironmentFailure($"{root} 空间不足，预计需 {needed / 1073741824d:F2} GiB，可用 {available / 1073741824d:F2} GiB。请释放空间后重试。");
    }
}
