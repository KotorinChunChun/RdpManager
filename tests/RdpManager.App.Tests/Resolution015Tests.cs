using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyResolutionAspectAndFit()
    {
        var first = new AspectResolutionFields(new(1920, 1080), true);
        var second = new AspectResolutionFields(new(1920, 1200), true);
        using var controls = Ui.Row(first.Width, first.Height, first.Lock, second.Width, second.Height, second.Lock);
        first.Width.Value = 1600;
        Require(first.Size == new ResolutionPreset(1600, 900), "Width did not update locked height.");
        first.Height.Value = 1152;
        Require(first.Size == new ResolutionPreset(2048, 1152) && second.Size == new ResolutionPreset(1920, 1200),
            "Height did not update locked width, or affected the second monitor.");
        first.SetPreset(new(1920, 1200));
        first.Width.Value = 1440;
        Require(first.Size == new ResolutionPreset(1440, 900), "Choosing a preset did not reset the ratio.");
        first.Lock.Checked = false;
        first.Height.Value = 901;
        Require(first.Size == new ResolutionPreset(1440, 901), "Unlocking did not allow independent dimensions.");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<SessionOptions>(
            """{"Width":1440,"Height":900,"Microphone":{"Id":"none","Name":"Disabled"},"Speaker":{"Id":"default","Name":"Default"}}""")!;
        Require(legacy.LockAspectRatio && legacy.Width == 1440 && legacy.Height == 900, "Old session options changed size or unlocked.");
        var display = System.Text.Json.JsonSerializer.Deserialize<MonitorDisplay>("""{"DeviceName":"A"}""");
        Require(display.LockAspectRatio, "Old individual monitor settings were not locked by default.");
        var sizes = new ResolutionPresetStore().List();
        Require(sizes.Contains(new(2048, 1152)) && sizes.Contains(new(3456, 1944)), "New default presets are missing.");
        Require(ResolutionComboBox.DescribeFit(new(2048, 1152), new(2048, 1152)) == "1:1で収まる" &&
            ResolutionComboBox.DescribeFit(new(2048, 1152), new(2048, 1151)) == "不足 横0px・縦1px",
            "The physical-pixel fit calculation is incorrect.");
    }
}
