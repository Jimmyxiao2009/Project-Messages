using System;
using System.IO;

namespace Yanshuai.Messages.Core
{
    /// <summary>当前宿主进程的架构；由 Platform 按 UWP 包/进程架构传入。</summary>
    public enum NativeHostArchitecture
    {
        Unknown = 0,
        X86 = 1,
        X64 = 2,
        Arm32 = 3,
        Arm64 = 4
    }

    public enum NativeLibraryStatus
    {
        Missing = 0,
        Invalid = 1,
        Incompatible = 2,
        Compatible = 3
    }

    /// <summary>PE 预检结果。错误分类用于把“缺文件”“坏文件”“架构不符”分开呈现。</summary>
    public sealed class NativeLibraryInspection
    {
        public NativeLibraryStatus Status { get; set; }
        public int Machine { get; set; }
        public string Message { get; set; } = "";

        public bool IsCompatible { get { return Status == NativeLibraryStatus.Compatible; } }
    }

    /// <summary>在 P/Invoke 前检查原生 DLL 的 PE Machine，防止错误架构加载导致宿主 fail-fast。</summary>
    public static class NativeLibraryInspector
    {
        public const int MachineX86 = 0x014C;
        public const int MachineX64 = 0x8664;
        public const int MachineArm32 = 0x01C0;
        public const int MachineArmNt = 0x01C4;
        public const int MachineArm64 = 0xAA64;

        public static bool HasCompatibleMachine(string path, NativeHostArchitecture host, int? requiredMachine = null)
        {
            return Inspect(path, host, requiredMachine).IsCompatible;
        }

        public static NativeLibraryInspection Inspect(string path, NativeHostArchitecture host, int? requiredMachine = null)
        {
            if (string.IsNullOrWhiteSpace(path))
                return new NativeLibraryInspection { Status = NativeLibraryStatus.Missing, Message = "没有指定原生库路径。" };
            if (!File.Exists(path))
                return new NativeLibraryInspection { Status = NativeLibraryStatus.Missing, Message = "找不到原生库文件。" };

            try
            {
                using (var stream = File.OpenRead(path))
                {
                    if (stream.Length < 0x40)
                        return new NativeLibraryInspection { Status = NativeLibraryStatus.Invalid, Message = "原生库文件过小，不是有效 PE 文件。" };

                    var header = new byte[6];
                    if (stream.Read(header, 0, header.Length) != header.Length
                        || header[0] != 'M' || header[1] != 'Z')
                        return new NativeLibraryInspection { Status = NativeLibraryStatus.Invalid, Message = "原生库缺少 DOS 头。" };

                    stream.Position = 0x3C;
                    var peOffsetBytes = new byte[4];
                    if (stream.Read(peOffsetBytes, 0, 4) != 4)
                        return new NativeLibraryInspection { Status = NativeLibraryStatus.Invalid, Message = "原生库 PE 偏移无效。" };
                    int peOffset = BitConverter.ToInt32(peOffsetBytes, 0);
                    if (peOffset < 0x40 || peOffset > stream.Length - 6)
                        return new NativeLibraryInspection { Status = NativeLibraryStatus.Invalid, Message = "原生库 PE 头越界。" };

                    stream.Position = peOffset;
                    if (stream.Read(header, 0, 6) != 6
                        || header[0] != 'P' || header[1] != 'E' || header[2] != 0 || header[3] != 0)
                        return new NativeLibraryInspection { Status = NativeLibraryStatus.Invalid, Message = "原生库缺少有效 PE 签名。" };

                    int machine = header[4] | (header[5] << 8);
                    bool compatible = IsCompatible(machine, host)
                        && (!requiredMachine.HasValue || machine == requiredMachine.Value);
                    if (compatible)
                        return new NativeLibraryInspection
                        {
                            Status = NativeLibraryStatus.Compatible,
                            Machine = machine,
                            Message = "原生库架构与宿主兼容。"
                        };

                    return new NativeLibraryInspection
                    {
                        Status = NativeLibraryStatus.Incompatible,
                        Machine = machine,
                        Message = string.Format("原生库 PE Machine=0x{0:X4}，与宿主架构 {1} 不兼容。",
                            machine, host)
                    };
                }
            }
            catch (Exception ex)
            {
                return new NativeLibraryInspection
                {
                    Status = NativeLibraryStatus.Invalid,
                    Message = "读取原生库 PE 头失败：" + ex.GetType().Name
                };
            }
        }

        private static bool IsCompatible(int machine, NativeHostArchitecture host)
        {
            switch (host)
            {
                case NativeHostArchitecture.X86:
                    return machine == MachineX86;
                case NativeHostArchitecture.X64:
                    return machine == MachineX64;
                case NativeHostArchitecture.Arm32:
                    // ARM32 宿主可加载普通 ARM32 或 W10M 的 ARMNT ABI；具体运行时仍可要求精确 Machine。
                    return machine == MachineArm32 || machine == MachineArmNt;
                case NativeHostArchitecture.Arm64:
                    return machine == MachineArm64;
                default:
                    return false;
            }
        }
    }
}
