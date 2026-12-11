namespace TrackFerry.CoreBridge.Audio;

/// <summary>
/// 5 段参量均衡器预设（1:1 对齐 TrackFerry 网页端 web/src/eq.ts 与电视端频点及预设）。
/// </summary>
public sealed record EqPreset(
    string Id,
    string Name,
    string Description,
    float[] GainsDb,
    float StereoWidth = 1.0f
);

public static class EqPresets
{
    public const int BandCount = 5;
    public const float MinGainDb = -12f;
    public const float MaxGainDb = 12f;

    /// <summary>
    /// 与网页端/电视端一致的 5 段中心频率（Hz）：低架 + 3 个峰值 + 高架。
    /// </summary>
    public static readonly int[] FrequenciesHz = [60, 230, 910, 3600, 14000];

    /// <summary>
    /// 用于界面显示的频点短标签。
    /// </summary>
    public static readonly string[] FrequencyLabels = ["60", "230", "910", "3.6k", "14k"];

    /// <summary>
    /// 8 套与 Web 端完全对齐的内置 EQ 预设。
    /// </summary>
    public static readonly IReadOnlyList<EqPreset> BuiltIn =
    [
        new("flat", "原声", "零染色直出，保持原始母带动态", [0f, 0f, 0f, 0f, 0f], 1.0f),
        new("pop", "流行", "柔和增强中频人声与轻快低频弹性", [-1.0f, 2.5f, 3.5f, 1.5f, -0.5f], 1.0f),
        new("rock", "摇滚", "强化鼓点下潜与高频吉他张力", [4.0f, 2.0f, -2.0f, 2.5f, 4.0f], 1.0f),
        new("vocal", "人声", "突出 910Hz–3.6kHz 歌者口型与结像", [-2.0f, -1.0f, 3.0f, 3.5f, 1.0f], 1.0f),
        new("classical", "古典", "舒展低频厅堂感与通透弦乐泛音", [3.0f, 1.0f, 0.0f, 1.0f, 3.0f], 1.0f),
        new("electronic", "电子", "澎湃低频冲击与明亮合成器高频", [4.5f, 1.5f, 0.0f, 2.0f, 4.0f], 1.0f),
        new("bass", "低音", "重点增强 60–230Hz 低频氛围下潜", [6.0f, 3.5f, 0.0f, 0.0f, 0.0f], 1.0f),
        new("stereo", "立体声", "轻微润色高低频并展宽声场（width 1.6）", [1.0f, 0.0f, 0.0f, 0.0f, 1.5f], 1.6f),
    ];

    public static EqPreset GetById(string id) =>
        BuiltIn.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? BuiltIn[0];

    public static float ClampGain(float db) => Math.Clamp(db, MinGainDb, MaxGainDb);

    /// <summary>
    /// 与网页端 eqPreamp 一致的前级衰减计算（防止提升频段削波）。
    /// </summary>
    public static float ComputePreampDb(EqPreset preset)
    {
        var peak = 0f;
        foreach (var g in preset.GainsDb)
        {
            if (g > peak) peak = g;
        }
        return -peak - (preset.StereoWidth > 1f ? 1.5f : 0f);
    }
}
