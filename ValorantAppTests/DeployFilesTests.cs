using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace ValorantAppTests
{
    [TestClass]
    public class DeployFilesTests
    {
        private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));

        [TestMethod]
        public void Dockerfile_PublishesForTargetArch()
        {
            string dockerfile = File.ReadAllText(Path.Combine(RepoRoot, "Dockerfile"));

            Assert.IsTrue(dockerfile.Contains("-a $TARGETARCH", StringComparison.Ordinal),
                "Dockerfile should publish with -a $TARGETARCH so builds follow the target platform.");
            Assert.IsFalse(Regex.IsMatch(dockerfile, @"-r\s+linux-"),
                "Dockerfile should not hardcode a -r linux-... runtime identifier.");
        }

        [TestMethod]
        public void RehearseScript_IsExecutableInGit()
        {
            var psi = new ProcessStartInfo("git", "ls-files -s deploy/k3d/rehearse.sh")
            {
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using var process = Process.Start(psi);
            Assert.IsNotNull(process, "Failed to start git process.");
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();

            Assert.AreEqual(0, process.ExitCode, $"git ls-files failed: {stderr}");
            Assert.IsTrue(stdout.StartsWith("100755 ", StringComparison.Ordinal),
                $"Expected deploy/k3d/rehearse.sh to have mode 100755 in git, got: {stdout.Trim()}");
        }

        [TestMethod]
        public void RehearseScript_FallbackLoadBalancerFailureStopsBeforeBuild()
        {
            var result = RunRehearse("lb-fails");
            Assert.AreNotEqual(0, result.ExitCode);
            StringAssert.Contains(result.Error, "Address already in use");
            StringAssert.Contains(result.Error, "k3d start failed");
            StringAssert.Contains(result.Calls, "docker start k3d-shamebot-dev-serverlb");
            Assert.IsFalse(result.Calls.Contains("docker build", StringComparison.Ordinal));
        }

        [TestMethod]
        public void RehearseScript_FallbackStartsContainersInOrderBeforeBuild()
        {
            var result = RunRehearse("fallback");
            Assert.AreEqual(42, result.ExitCode); // The build stub deliberately stops the script.
            int stop = result.Calls.IndexOf("docker stop k3d-shamebot-dev-tools", StringComparison.Ordinal);
            int server = result.Calls.IndexOf("docker start k3d-shamebot-dev-server-0", StringComparison.Ordinal);
            int lb = result.Calls.IndexOf("docker start k3d-shamebot-dev-serverlb", StringComparison.Ordinal);
            int ready = result.Calls.IndexOf("kubectl --context k3d-shamebot-dev get --raw /readyz", StringComparison.Ordinal);
            int build = result.Calls.IndexOf("docker build", StringComparison.Ordinal);
            Assert.IsTrue(stop >= 0 && stop < server && server < lb && lb < ready && ready < build, result.Calls);
        }

        [TestMethod]
        public void RehearseScript_ReadinessTimeoutReportsDiagnosticsBeforeBuild()
        {
            var result = RunRehearse("not-ready");
            Assert.AreNotEqual(0, result.ExitCode);
            StringAssert.Contains(result.Error, "connection refused");
            StringAssert.Contains(result.Error, "k3d start failed");
            StringAssert.Contains(result.Calls, "kubectl --context k3d-shamebot-dev get --raw /readyz");
            StringAssert.Contains(result.Calls, "docker inspect");
            StringAssert.Contains(result.Calls, "docker logs --tail");
            Assert.IsFalse(result.Calls.Contains("docker build", StringComparison.Ordinal));
        }

        private static (int ExitCode, string Error, string Calls) RunRehearse(string scenario)
        {
            string directory = Path.Combine(Path.GetTempPath(), "rehearse-test-" + Guid.NewGuid());
            Directory.CreateDirectory(directory);
            try
            {
                string stub = """
                    #!/bin/bash
                    name=${0##*/}
                    echo "$name $*" >> "$CALL_LOG"
                    case "$name $*" in
                      'k3d cluster start '*) echo 'k3d start failed' >&2; exit 1 ;;
                      'docker stop '*) exit 0 ;;
                      'docker start k3d-shamebot-dev-serverlb')
                        if [ "$SCENARIO" = lb-fails ]; then echo 'Address already in use' >&2; exit 1; fi ;;
                      'docker build '*) exit 42 ;;
                      'kubectl --context k3d-shamebot-dev get --raw /readyz'*)
                        if [ "$SCENARIO" = not-ready ]; then echo 'connection refused' >&2; exit 1; fi ;;
                    esac
                    exit 0
                    """;
                foreach (string name in new[] { "docker", "k3d", "kubectl", "sleep" })
                {
                    string path = Path.Combine(directory, name);
                    File.WriteAllText(path, stub.Replace("\r\n", "\n"));
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                string dummy = Path.Combine(directory, "dummy");
                File.WriteAllText(dummy, "");
                string log = Path.Combine(directory, "calls");
                var psi = new ProcessStartInfo("bash")
                {
                    WorkingDirectory = RepoRoot,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(Path.Combine(RepoRoot, "deploy/k3d/rehearse.sh"));
                psi.ArgumentList.Add(dummy);
                psi.Environment["PATH"] = directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
                psi.Environment["CALL_LOG"] = log;
                psi.Environment["SCENARIO"] = scenario;
                using var process = Process.Start(psi);
                Assert.IsNotNull(process);
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();
                process.WaitForExit();
                return (process.ExitCode, stderr, File.Exists(log) ? File.ReadAllText(log) : stdout);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }
    }
}
