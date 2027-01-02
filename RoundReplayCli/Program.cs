using System.Text;
using System.Globalization;
using System.Numerics;
using System.Diagnostics;
using System.Text.Json;
using ValorantAppTests;

namespace RoundReplayCli
{
    public static class Program
    {
        public static int Main(string[] args) => Run(args, Console.OpenStandardOutput(), Console.Error);
        public static int Run(string[] args, Stream stdout, TextWriter stderr)
        {
            if (!(args.Length == 3 && args[0] == "batch") && !(args.Length == 2 && args[0] == "validate") && !(args.Length == 3 && args[0] == "compare") && !(args.Length == 4 && (args[0] == "convert" || args[0] == "analyze")))
            {
                Usage(stderr);
                return 2;
            }

            try
            {
                if (args[0] == "batch")
                {
                    if (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int passes) || passes < 1)
                    {
                        Usage(stderr);
                        return 2;
                    }
                    var paths = File.ReadAllLines(args[2]);
                    for (int pass = 0; pass < passes; pass++)
                    {
                        long start = Stopwatch.GetTimestamp();
                        foreach (var path in paths)
                        {
                            JsonDocument doc;
                            try { doc = JsonDocument.Parse(Read(path)); }
                            catch (JsonException) { throw new ContractException("invalid_json"); }
                            using (doc)
                            using (var buffer = new MemoryStream())
                            {
                                var root = doc.RootElement;
                                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                                    throw new ContractException("invalid_input");
                                int m = 0;
                                foreach (var match in data.EnumerateArray())
                                {
                                    if (!match.TryGetProperty("rounds", out var rounds) || rounds.ValueKind != JsonValueKind.Array)
                                        throw new ContractException("invalid_input");
                                    for (int round = 1; round <= rounds.GetArrayLength(); round++)
                                    {
                                        buffer.Write(Converter.ConvertParsed(root, m, round, false, true));
                                        buffer.WriteByte(10);
                                    }
                                    m++;
                                }
                                if (pass == passes - 1) stdout.Write(buffer.ToArray());
                            }
                        }
                        stderr.WriteLine("pass_ns " + (long)(Stopwatch.GetElapsedTime(start).TotalNanoseconds));
                    }
                    return 0;
                }
                if (args[0] is "convert" or "analyze")
                {
                    if (!ParseIndex(args[2], out var match) || !ParseIndex(args[3], out var round))
                    {
                        Usage(stderr);
                        return 2;
                    }

                    byte[] output = Converter.Convert(Read(args[1]), match, round, args[0] == "analyze");
                    stdout.Write(output);
                    return 0;
                }

                string expected = Read(args[1]);
                string? error = RoundReplayContract.Validate(expected);
                if (error != null)
                    return Error(stdout, error);
                if (args[0] == "compare")
                {
                    string actual = Read(args[2]);
                    error = RoundReplayContract.Validate(actual);
                    if (error != null)
                        return Error(stdout, error);
                    return RoundReplayContract.Compare(expected, actual) ? 0 : 1;
                }

                return 0;
            }
            catch (ContractException e)
            {
                return Error(stdout, e.Code);
            }
            catch (DecoderFallbackException)
            {
                return Error(stdout, "invalid_json");
            }
            catch (Exception e)when (e is System.Text.Json.JsonException or OverflowException or InvalidOperationException or FormatException)
            {
                return Error(stdout, args[0] is "convert" or "analyze" or "batch" ? "invalid_input" : "invalid_replay");
            }
            catch (Exception e)when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                stderr.WriteLine("Unable to read input file.");
                return 2;
            }
        }

        private static bool ParseIndex(string text, out int value)
        {
            value = 0;
            if (!BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                return false;
            value = number < int.MinValue ? int.MinValue : number > int.MaxValue ? int.MaxValue : (int)number;
            return true;
        }

        private static void Usage(TextWriter stderr)
        {
            stderr.WriteLine("Usage: validate <replay.json> | compare <expected.json> <actual.json> | " + "convert <input.json> <matchIndex> <round> | analyze <input.json> <matchIndex> <round> | " + "batch <passes> <listfile>");
        }

        private static string Read(string path)
        {
            var bytes = File.ReadAllBytes(path);
            int start = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            return new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
        }

        private static int Error(Stream stdout, string code)
        {
            byte[] bytes = Encoding.UTF8.GetBytes("{\"error\":\"" + code + "\"}");
            stdout.Write(bytes);
            return 1;
        }
    }
}
