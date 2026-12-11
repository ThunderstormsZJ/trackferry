using TrackFerry.CoreBridge.Audio;
using Xunit;

namespace TrackFerry.Desktop.Tests;

public sealed class EqPresetsTests
{
    [Fact]
    public void BuiltInPresets_AlignWithWebFiveBandsAndEightPresets()
    {
        Assert.Equal(8, EqPresets.BuiltIn.Count);
        Assert.Equal(5, EqPresets.BandCount);
        Assert.Equal(new[] { 60, 230, 910, 3600, 14000 }, EqPresets.FrequenciesHz);
        Assert.Equal(5, EqPresets.FrequencyLabels.Length);

        var ids = EqPresets.BuiltIn.Select(p => p.Id).ToArray();
        Assert.Equal(new[] { "flat", "pop", "rock", "vocal", "classical", "electronic", "bass", "stereo" }, ids);
        Assert.Equal(1.6f, EqPresets.GetById("stereo").StereoWidth);

        foreach (var preset in EqPresets.BuiltIn)
        {
            Assert.Equal(EqPresets.BandCount, preset.GainsDb.Length);
            Assert.All(preset.GainsDb, g => Assert.InRange(g, EqPresets.MinGainDb, EqPresets.MaxGainDb));
        }

        Assert.Equal(EqPresets.MaxGainDb, EqPresets.ClampGain(24f));
        Assert.Equal(EqPresets.MinGainDb, EqPresets.ClampGain(-30f));
    }
}
