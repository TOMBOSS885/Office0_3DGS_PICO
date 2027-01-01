#if UNITY_EDITOR_WIN
using System;
using System.IO;

namespace RoomXR
{
    // Keep backend-specific switches out of the transport, receiver and renderer.
    public readonly struct LocalMapper
    {
        public readonly string Name, Arguments, GpsRoot;
        public readonly bool NeedsOpenCv;

        LocalMapper(string name, string arguments, bool needsOpenCv = false, string gpsRoot = null)
        {
            Name = name;
            Arguments = string.IsNullOrEmpty(arguments) ? $"--mapper {name}" : $"--mapper {name} {arguments}";
            NeedsOpenCv = needsOpenCv;
            GpsRoot = gpsRoot;
        }

        // A registered Python backend uses its own defaults. Never pass a
        // free-form command or extra command-line flags from the Inspector.
        public static LocalMapper Registered(string name)
        {
            if (!ValidName(name))
                throw new ArgumentException("请填写服务端已注册的其他算法名。内置算法请直接在下拉框选择。");
            return new LocalMapper(name, "");
        }

        public static bool ValidName(string name) =>
            !string.IsNullOrEmpty(name) && name != "fusion" && name != "gpsslam" &&
            System.Text.RegularExpressions.Regex.IsMatch(
                name, @"\A[a-zA-Z][a-zA-Z0-9_-]*\z");

        public static LocalMapper Fusion(int stride, int voxelMm, bool estimatePose) =>
            new LocalMapper("fusion", $"--tracking {(estimatePose ? "odometry" : "dataset")} --stride {stride} --voxel-mm {voxelMm}", estimatePose);

        public static LocalMapper GpsSlam(string root, string preset, int device, int blocks, bool floatRgb)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                throw new DirectoryNotFoundException("请先在实时高斯地图中选择 GPS-SLAM 仓库目录。");
            if (preset != "quick" && preset != "balanced" && preset != "detail")
                throw new ArgumentException("未知的 GPS-SLAM 预设。");
            return new LocalMapper("gpsslam", $"--gps-preset {preset} --gps-device {device} " +
                $"--gps-blocks {blocks} --gps-rgb {(floatRgb ? "float32" : "uint8")}", gpsRoot: Path.GetFullPath(root));
        }
    }
}
#endif
