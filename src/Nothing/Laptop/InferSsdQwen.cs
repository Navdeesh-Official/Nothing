using System.Diagnostics;
using System.Globalization;

namespace Nothing;

internal static class InferSsdQwen
{
    public const int Port = 8080;
    public const int Context = 8192;
    private const string Name = "Qwen 4 35B A3B";
    private const string Quantization = "UD-Q4_K_M";
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "inferssd");
    private static readonly string Executable = Path.Combine(Root, "current", "bin", "inferssd.exe");
    private static readonly string Settings = Path.Combine(Root, "app", "speed-settings.ssd");
    private static readonly string ModelDirectory = Path.Combine(Root, "models", $"unsloth--Qwen4-35B-A3B-GGUF--{Quantization}", Quantization);
    private static readonly string FirstShard = Path.Combine(ModelDirectory, $"Qwen4-35B-A3B-{Quantization}-00001-of-00002.gguf");
    private static readonly string SecondShard = Path.Combine(ModelDirectory, $"Qwen4-35B-A3B-{Quantization}-00002-of-00002.gguf");

    public static ModelSlot CreateSlot(int slot)
    {
        string? missing = null;
        long stamp = 0;
        foreach (var file in new[] { Executable, Settings, FirstShard, SecondShard }.Select(path => new FileInfo(path)))
        {
            if (file.Exists) stamp = HashCode.Combine(stamp, file.LastWriteTimeUtc.Ticks, file.Length);
            else missing ??= file.Name;
        }
        return new(slot, Name, FirstShard, false, null, Quantization, Context, Context, null, missing, stamp)
        {
            UsesInferSsd = true,
        };
    }

    public static EngineProcess Start()
    {
        ProcessStartInfo info = EngineProcess.Startup(Executable,
            ["serve", "-m", FirstShard, "--context", Context.ToString(CultureInfo.InvariantCulture), "--settings", Settings]);
        info.WorkingDirectory = Root;
        info.Environment["LLAMA_ARG_MMPROJ_AUTO"] = "0";
        info.Environment["LLAMA_ARG_SPEC_TYPE"] = "none";
        return new(info, Port, "LLAMA_API_KEY");
    }
}
