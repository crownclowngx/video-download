using System.Globalization;

namespace VideoDownload.Providers.DingTalk;

// 只读与目标绑定的官网响应。没有明确下载权时，即便有播放地址也不交给传输层。
public static class DingTalkResponses
{
    internal static string Field(this JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.Number or JsonValueKind.String ? value.ToString() : "";

    internal static JsonElement Child(this JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static SaveRight Permission(JsonElement value, params JsonElement[] parents)
    {
        // 上层拒绝对所有子项生效。上层允许不能代替当前录像自己的下载权。
        foreach (var item in parents.Append(value))
        {
            if (item.Child("isEncrypted").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False)
                || item.Child("isDrm").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False)
                || item.Child("canDownload").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True))
                return SaveRight.Denied;
        }
        return value.Child("canDownload").ValueKind == JsonValueKind.True ? SaveRight.Granted : SaveRight.Unknown;
    }

    private static string Scope(params JsonElement[] items)
    {
        var ids = items.Select(item => item.Field("corpId")).Where(s => s != "").Distinct().ToArray();
        return ids is [var corp] && DingLink.Valid(corp) ? corp :
            throw new InvalidDataException("钉钉未确认唯一的资源所属组织。");
    }

    internal static double Milliseconds(JsonElement obj, string name) =>
        long.TryParse(obj.Field(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n / 1000d : 0;

    internal static Uri? Playlist(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !DingTalkTransfer.IsPlaylist(uri)) return null;
        return uri;
    }

    // 解析器是严格的候选契约。实际网页改版、字段缺失、缺少版本均不能推断为成功。
    public static DingPage? Web(DingLink link, JsonElement root, string identity)
    {
        if (root.ValueKind != JsonValueKind.Object || root.Field("code") is not ("" or "0" or "200")
            || root.Child("success").ValueKind == JsonValueKind.False) return null;
        var data = root.Child("data").ValueKind == JsonValueKind.Object ? root.GetProperty("data") : root;
        switch (link.Kind)
        {
            case DingKind.Live:
                var model = data.Child("openLiveDetailModel");
                var detail = data;
                if (data.Child("liveDetails") is { ValueKind: JsonValueKind.Array } list)
                {
                    var found = list.EnumerateArray().Where(v => v.Child("openLiveDetailModel").Field("uuid") == link.Id)
                        .Take(2).ToArray();
                    if (found.Length != 1) return null;
                    detail = found[0];
                    model = detail.Child("openLiveDetailModel");
                }
                var rooms = new[] { data, detail, model }.Select(x => x.Field("roomId")).Where(s => s != "").Distinct();
                if (model.Field("uuid") != link.Id || !rooms.SequenceEqual([link.Parent])) return null;
                var liveTitle = DingTalkSite.Title(model.Field("title"), "钉钉直播回放");
                var liveRight = Permission(model, root, data, detail);
                if (liveRight == SaveRight.Granted && (model.Child("isLiving").ValueKind == JsonValueKind.True
                    || model.Field("playbackUrl") == ""))
                    liveRight = SaveRight.Processing;
                return new(liveTitle, Scope(root, data, detail, model), identity,
                    [new(link.Id, link.Id, link.Id, liveTitle, liveRight,
                        Playlist(model.Field("playbackUrl")))]);
            case DingKind.Drive:
                if (data.Field("spaceId") != link.Parent || data.Field("fileId") != link.Id) return null;
                var version = data.Field("version");
                if (!DingLink.Valid(version)) return null;
                var name = DingTalkSite.Title(data.Field("fileName"), "钉盘视频");
                return new(name, Scope(root, data), identity,
                    [new(link.Id, link.Id, version, name, Permission(data, root),
                        Playlist(data.Field("playUrl")), Milliseconds(data, "duration"))]);
            case DingKind.Minutes:
                if (data.Field("taskUuid") != link.Id) return null;
                var minutes = DingTalkSite.Title(data.Field("title"), "钉钉闪记");
                var video = data.Child("video");
                if (data.Child("hasVideo").ValueKind == JsonValueKind.False)
                    return new(minutes, Scope(root, data), identity,
                        [new(link.Id, link.Id, link.Id, minutes, SaveRight.NoVideo)]);
                var mediaId = video.Field("mediaId");
                if (!DingLink.Valid(mediaId)) return null;
                return new(minutes, Scope(root, data, video), identity,
                    [new(link.Id, mediaId, mediaId, minutes, Permission(video, root, data),
                        Playlist(video.Field("playUrl")), Milliseconds(video, "duration"))]);
            case DingKind.Meeting:
                if (data.Field("conferenceId") != link.Id ||
                    data.Child("videoList") is not { ValueKind: JsonValueKind.Array } videos ||
                    videos.GetArrayLength() > 1000) return null;
                var items = videos.EnumerateArray().Select(v => new DingVideo(v.Field("recordId"),
                    v.Field("mediaId"), v.Field("mediaId"), v.Field("title"), Permission(v, root, data),
                    Playlist(v.Field("playUrl")), Milliseconds(v, "duration"))).ToArray();
                if (new[] { root, data }.Any(x => x.Child("hasMore").ValueKind is not
                        (JsonValueKind.False or JsonValueKind.Undefined) || x.Field("nextToken") != "")
                    || items.Select(x => x.Record).Distinct().Count() != items.Length)
                    throw new InvalidDataException("会议录像列表尚不完整，请核对后重试。");
                return new(DingTalkSite.Title(data.Field("title"), "会议录制"),
                    Scope([root, data, .. videos.EnumerateArray()]), identity, items);
            default: return null;
        }
    }
}
