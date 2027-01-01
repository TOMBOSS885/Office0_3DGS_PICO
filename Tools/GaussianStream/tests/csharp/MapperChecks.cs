using System;
using RoomXR;

// Exercise the launcher and both progress surfaces without starting a process.
internal static class MapperChecks
{
    static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    static void Progress(string line, string expected, string level, bool partial = false)
    {
        var status = MapperProgress.Parse("12:34:56 " + line);
        var console = MapMonitorLines.Format("LIVE_TX 12:34:56 " + line);
        Check(status.Text.Contains(expected) && status.Partial == partial, line);
        Check(console.level == level && console.text == "[地图] " + status.Text, "monitor differs");
    }

    public static void Main()
    {
        var mapper = LocalMapper.Registered("extra_mapper-2");
        Check(mapper.Arguments == "--mapper extra_mapper-2" && mapper.GpsRoot == null &&
              !mapper.NeedsOpenCv, "inherited flags from another backend");
        foreach (var key in new[] { null, "", "gpsslam", "fusion", "--help", "x --fps 30", "x/y", "x\n" })
        {
            try { LocalMapper.Registered(key); throw new Exception("accepted invalid key"); }
            catch (ArgumentException) { }
        }
        Check(LocalMapper.Fusion(7, 16, true).Arguments ==
              "--mapper fusion --tracking odometry --stride 7 --voxel-mm 16", "fusion arguments");
        Check(LocalMapper.GpsSlam(".", "quick", 0, 98304, false).Arguments ==
              "--mapper gpsslam --gps-preset quick --gps-device 0 --gps-blocks 98304 --gps-rgb uint8", "GPS arguments");
        Progress("INFO mapper_progress done=8 total=live rev=4 fps=6.4 inputGaps=2", "地图 v4", "OK");
        Progress("INFO fusion done=3 total=7 integrated=2 tracking=lost fps=8 lost=1 noDepth=0 inputGaps=0",
                 "融合 2", "WAIT");
        Progress("INFO gps_progress done=13 total=48 mapped=13 inputGaps=0 fps=7", "已优化至 13", "OK");
        Progress("WARNING GPS-SLAM tracking partial=13 failed=19 input=18", "第 19 帧", "WAIT", true);
        Check(MapperProgress.Parse("12:34:56 INFO other partial=1").Text == null, "foreign partial");
        Console.WriteLine("PASS mapper options, progress, tracking loss and partial completion");
    }
}
