using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using VideoDownload.Optimization;
using static VideoDownload.Ui;

namespace VideoDownload;

public partial class MainWindow
{
    private async Task Trial(ClipDraft draft)
    {
        if (busy != null || optimizations == null) return;
        var processor = optimizations.Processor;
        var files = draft.Source.Files.Where(draft.Selection.Contains).ToList();
        if (files.Count == 0) return;
        int choice = draft.Trial == null ? 0 : Math.Max(0, files.IndexOf(draft.Trial));
        var input = files[choice];
        if (draft.Trial != input) draft.Start = 0;
        var time = T("", 13);
        var start = new Slider { Minimum = 0, Maximum = Math.Max(0, input.Seconds - 10), Value = draft.Start };
        var still = new Image { Height = compact ? 158 : 242, Stretch = Stretch.Uniform };
        var note = T("", 13, "SecondaryText");
        Bitmap? bitmap = null;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        CancellationTokenSource? pending = null;
        async Task Seek()
        {
            pending?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            pending = request;
            var ct = request.Token;
            draft.Start = start.Value;
            draft.Trial = input;
            time.Text = $"{ClipDuration(start.Value)} – {ClipDuration(Math.Min(input.Seconds, start.Value + 10))}";
            note.Text = "正在读取起始画面…";
            try
            {
                await Task.Delay(260, ct);
                var bytes = await processor.Still(input, draft.Start, ct);
                ct.ThrowIfCancellationRequested();
                var next = new Bitmap(new MemoryStream(bytes));
                still.Source = next;
                bitmap?.Dispose();
                bitmap = next;
                note.Text = $"原片 {input.Width} × {input.Height}  ·  拖动选择片段起点";
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception) { note.Text = "暂时无法读取静帧，可以选择其他片段。"; }
            finally { if (pending == request) pending = null; }
        }
        var videos = ChooseIndex(files.Select(f => f.Relative).ToArray(), choice, i =>
        {
            input = files[i];
            start.Maximum = Math.Max(0, input.Seconds - 10);
            start.Value = 0;
            _ = Seek();
        }, 410);
        start.ValueChanged += (_, _) => _ = Seek();
        _ = Seek();
        var body = V(10, Col("*,Auto", videos, time), still, start, note);
        bool accept = await Dialog("选择试优化片段", body, "开始试优化", "取消", 660);
        session.Cancel();
        still.Source = null;
        bitmap?.Dispose();
        if (!accept || closing) return;
        var label = Wrap("正在准备预览…");
        var bar = ProgressStrip("Progress");
        Comparison? preview = null;
        await Run("试优化片段", async ct =>
        {
            var progress = new Progress<Reading>(p =>
            {
                label.Text = p.Speed > 0 ? $"{p.Stage}  {p.Fraction:P0}  ·  {p.Speed:F1} FPS" : p.Stage;
                bar.IsIndeterminate = p.Fraction <= 0;
                bar.Value = p.Fraction;
            });
            var binding = await CheckBinding(draft.Options, ct);
            preview = await processor.Compare(input, draft.Options, binding.Key, draft.Start, progress, ct);
            draft.Sample = preview.Sample;
        }, label, bar);
        using (preview)
        {
            if (closing) return;
            if (preview == null)
            {
                if (message.Length > 0) await Tell("试优化未完成", message);
                return;
            }
            try { await ShowComparison(preview, input, draft); }
            catch (Exception ex) { if (!closing) await Tell("无法显示对比", LocalData.Reason(ex)); }
        }
    }

    private sealed class FramePair : Control
    {
        public Bitmap? Frame;
        public bool Zoom;
        public double X = .5, Y = .5;
        public override void Render(DrawingContext context)
        {
            if (Frame == null) return;
            double w = (Bounds.Width - 12) / 2;
            for (int i = 0; i < 2; i++)
            {
                var image = Frame.Size;
                var source = new Rect(i * image.Width / 2, 0, image.Width / 2, image.Height);
                context.DrawImage(Frame, source, new Rect(i * (w + 12), 0, w, w * 9 / 16));
            }
        }
    }

    private async Task ShowComparison(Comparison preview, Clip input, ClipDraft draft)
    {
        double width = Math.Min(1060, Bounds.Width - 72);
        var pair = new FramePair { Height = (width - 66) * 9 / 32, ClipToBounds = true };
        var pos = new Slider { Minimum = 0, Maximum = preview.Frames - 1, TickFrequency = 1, IsSnapToTickEnabled = true };
        var clock = T("", 13);
        var playback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        var play = B("播放", () => { }, "play", "outline");
        var zoom = B("放大细节", () => { }, "search", "outline");
        void Pause()
        {
            playback.Stop();
            play.Content = H(7, Icon("play"), T("播放"));
        }
        var detail = T("", 13, "SecondaryText");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        CancellationTokenSource? pending = null;
        var requests = new List<Task>();
        async Task Detail()
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            pending = request;
            var ct = request.Token;
            detail.Text = "读取原始像素…";
            try
            {
                await Task.Delay(180, ct);
                var bytes = await optimizations!.Processor.Detail(preview, (int)pos.Value, pair.X, pair.Y, ct);
                ct.ThrowIfCancellationRequested();
                var old = pair.Frame;
                pair.Frame = new Bitmap(new MemoryStream(bytes));
                old?.Dispose();
                pair.InvalidateVisual();
                detail.Text = "原分辨率裁切 · 移动鼠标查看对应区域";
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception) { detail.Text = "读取细节失败，请拖动时间轴重试"; }
            finally { if (pending == request) pending = null; }
        }
        void Frame()
        {
            pending?.Cancel();
            detail.Text = "";
            int index = (int)pos.Value;
            try
            {
                clock.Text = $"{index / 10d:F1} / {preview.Frames / 10d:F1} 秒";
                if (pair.Zoom)
                {
                    requests.RemoveAll(t => t.IsCompleted);
                    requests.Add(Detail());
                    return;
                }
                var old = pair.Frame;
                pair.Frame = new Bitmap(preview.Frame(index));
                old?.Dispose();
                pair.InvalidateVisual();
            }
            catch (Exception) { Pause(); clock.Text = "片段读取失败"; }
        }
        pos.ValueChanged += (_, _) => Frame();
        playback.Tick += (_, _) => { if (pos.Value >= pos.Maximum) Pause(); else pos.Value++; };
        play.Click += (_, _) =>
        {
            if (playback.IsEnabled) Pause();
            else
            {
                if (pair.Zoom) { pair.Zoom = false; zoom.Content = T("放大细节"); Frame(); }
                if (pos.Value >= pos.Maximum) pos.Value = 0;
                play.Content = H(7, Icon("pause"), T("暂停"));
                playback.Start();
            }
        };
        zoom.Click += (_, _) =>
        {
            Pause();
            pair.Zoom = !pair.Zoom;
            zoom.Content = T(pair.Zoom ? "完整画面" : "放大细节");
            Frame();
        };
        pair.PointerMoved += (_, e) =>
        {
            if (!pair.Zoom) return;
            var p = e.GetPosition(pair);
            double w = (pair.Bounds.Width - 12) / 2;
            pair.X = Math.Clamp((p.X > w ? p.X - w - 12 : p.X) / w, 0, 1);
            pair.Y = Math.Clamp(p.Y / pair.Bounds.Height, 0, 1);
            Frame();
        };
        Frame();
        var scale = draft.Options.Scale;
        var estimate = preview.Sample.Speed > 0 && input.Fps > 0 ? $" · 约 {preview.Sample.Speed:F1} FPS · 本节预计 {EstimatedTime(input.Weight / preview.Sample.Speed)}" : "";
        try
        {
            var content = V(10, Col("*,Auto,Auto", T(input.Name), Pad(detail, 8), zoom),
                Col("*,*", T($"原始画面 · {input.Height}p"), T($"优化后 · {input.Height * scale}p", 14, "Accent", true)),
                pair, Col("Auto,*,Auto", play, Pad(pos, 12), clock),
                T($"片段起点 {ClipDuration(draft.Start)} · 静音 · 预计成品 {Bytes(Capacity.Estimate(input, draft.Options, preview.Sample.EngineKey, preview.Sample))}{estimate}", 13, "SecondaryText"));
            await Dialog("试优化对比", content, "使用当前参数", "调整参数", width);
        }
        finally
        {
            playback.Stop();
            session.Cancel();
            await Task.WhenAll(requests);
            pair.Frame?.Dispose();
            pair.Frame = null;
        }
    }
}
