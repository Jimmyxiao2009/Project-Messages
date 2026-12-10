using System;
using System.IO;

namespace Yanshuai.Messages.Core
{
    /// <summary>在 P/Invoke 前检查原生 DLL 的 PE Machine，防止错误架构加载导致宿主 fail-fast。</summary>
    public static class NativeLibraryInspector
    {
        public static bool HasCompatibleMachine(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    var header = new byte[6];
                    if (stream.Read(header, 0, header.Length) != header.Length
                        || header[0] != 'M' || header[1] != 'Z') return false;
                    stream.Position = 0x3C;
                    var peOffsetBytes = new byte[4];
                    if (stream.Read(peOffsetBytes, 0, 4) != 4) return false;
                    int peOffset = BitConverter.ToInt32(peOffsetBytes, 0);
                    if (peOffset < 0 || peOffset > stream.Length - 6) return false;
                    stream.Position = peOffset;
                    if (stream.Read(header, 0, 6) != 6
                        || header[0] != 'P' || header[1] != 'E' || header[2] != 0 || header[3] != 0) return false;
                    int machine = header[4] | (header[5] << 8);
                    return machine == 0x01C0 || machine == 0xAA64;
                }
            }
            catch (Exception) { return false; }
        }
    }
}
