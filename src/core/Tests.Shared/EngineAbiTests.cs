using System.Diagnostics;
using System.Runtime.InteropServices;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Tests.Shared;

public sealed class EngineAbiTests
{
    private static string FindHeader()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "engines", "common", "hydra_ipc.h");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("engines/common/hydra_ipc.h not found");
    }

    private static (int exit, string stdout, string stderr) Run(ProcessStartInfo psi)
    {
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEnd();
        var se = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, so, se);
    }

    [Fact]
    public void StructSizes_MatchAcrossLanguages()
    {
        var header = FindHeader();
        var dir = Path.GetDirectoryName(header)!;
        var temp = Path.Combine(Path.GetTempPath(), "hydra-abi-" + Guid.NewGuid());
        Directory.CreateDirectory(temp);
        try
        {
            var src = Path.Combine(temp, "sizes.cpp");
            File.WriteAllText(src, $@"
#include ""hydra_ipc.h""
#include <cstdio>
int main() {{
  std::printf(""HeadRegister=%zu\n"", sizeof(HydraV2HeadRegister));
  std::printf(""HeadHeartbeat=%zu\n"", sizeof(HydraV2HeadHeartbeat));
  std::printf(""PrefixDelta=%zu\n"", sizeof(HydraV2PrefixDelta));
  std::printf(""ExecRequest=%zu\n"", sizeof(HydraV2ExecRequest));
  std::printf(""TokenEvent=%zu\n"", sizeof(HydraV2TokenEvent));
  std::printf(""Abort=%zu\n"", sizeof(HydraV2Abort));
  std::printf(""SlotEvict=%zu\n"", sizeof(HydraV2SlotEvict));
  return 0;
}}
");
            var exe = Path.Combine(temp, "sizes");
            var psi = new ProcessStartInfo("g++")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-std=c++17");
            psi.ArgumentList.Add("-I");
            psi.ArgumentList.Add(dir);
            psi.ArgumentList.Add(src);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(exe);
            var (exit, _, err) = Run(psi);
            Assert.True(exit == 0, "g++ compile failed: " + err);

            var run = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            var (rex, rout, rerr) = Run(run);
            Assert.True(rex == 0, "running sizes failed: " + rerr);

            var map = new Dictionary<string, int>();
            foreach (var line in rout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('=');
                if (parts.Length == 2 && int.TryParse(parts[1], out var v))
                    map[parts[0]] = v;
            }

            Assert.Equal(HydraV2Abi.HeadRegisterSize, map["HeadRegister"]);
            Assert.Equal(HydraV2Abi.HeadHeartbeatSize, map["HeadHeartbeat"]);
            Assert.Equal(HydraV2Abi.PrefixDeltaSize, map["PrefixDelta"]);
            Assert.Equal(HydraV2Abi.ExecRequestSize, map["ExecRequest"]);
            Assert.Equal(HydraV2Abi.TokenEventSize, map["TokenEvent"]);
            Assert.Equal(HydraV2Abi.AbortSize, map["Abort"]);
            Assert.Equal(HydraV2Abi.SlotEvictSize, map["SlotEvict"]);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Fact]
    public void RoundTrip_HeadRegister_CrossLanguage()
    {
        var header = FindHeader();
        var dir = Path.GetDirectoryName(header)!;
        var temp = Path.Combine(Path.GetTempPath(), "hydra-rt-" + Guid.NewGuid());
        Directory.CreateDirectory(temp);
        try
        {
            var src = Path.Combine(temp, "rt.cpp");
            File.WriteAllText(src, $@"
#include ""hydra_ipc.h""
#include <cstdio>
#include <unistd.h>
int main() {{
  HydraV2HeadRegister r;
  if (fread(&r, sizeof(r), 1, stdin) != 1) return 1;
  std::printf(""abi=%u flags=%u gpu=%u vram=%llu max=%llu boot=%llu\n"",
    r.abi_version, r.flags, r.gpu_count,
    (unsigned long long)r.total_vram_bytes,
    (unsigned long long)r.max_concurrent,
    (unsigned long long)r.boot_id);
  return 0;
}}
");
            var exe = Path.Combine(temp, "rt");
            var psi = new ProcessStartInfo("g++")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-std=c++17");
            psi.ArgumentList.Add("-I");
            psi.ArgumentList.Add(dir);
            psi.ArgumentList.Add(src);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(exe);
            var (exit, _, err) = Run(psi);
            Assert.True(exit == 0, "g++ compile failed: " + err);

            var payload = new HeadRegisterPayload(1, 0x07, 2, 12345UL, 99UL, 42UL);
            var buf = new byte[HydraV2Abi.HeadRegisterSize];
            HydraV2Codec.WriteHeadRegister(buf, payload);

            var run = new ProcessStartInfo(exe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(run)!;
            p.StandardInput.BaseStream.Write(buf);
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);

            // abi=1 flags=7 gpu=2 vram=12345 max=99 boot=42
            Assert.Contains("abi=1", output);
            Assert.Contains("flags=7", output);
            Assert.Contains("gpu=2", output);
            Assert.Contains("vram=12345", output);
            Assert.Contains("max=99", output);
            Assert.Contains("boot=42", output);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }
}
