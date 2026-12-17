"""Exercise the PowerShell entry point with a native, isolated Docker double."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[3]
DOCKER = r'''
using System;
using System.IO;

class Docker {
    static int Main(string[] args) {
        string call = String.Join(" ", args);
        File.AppendAllText("docker.calls", call + Environment.NewLine);
        if (call.StartsWith("image inspect ")) {
            if (call.EndsWith("api:current") && Environment.GetEnvironmentVariable("CACHE") == "base-only") return 1;
            if (call.EndsWith("-upgraded") && Environment.GetEnvironmentVariable("CACHE") == "absent") {
                Console.WriteLine("[]");
                return 1;
            }
            Console.WriteLine("sha256:" + new string('a', 64));
        }
        if (call.StartsWith("images ")) Console.WriteLine("mcr.microsoft.com/dotnet/aspnet:10.0-noble-upgraded");
        if (call.Contains("config --format json")) Console.WriteLine(
            "{\"services\":{\"api\":{\"image\":\"api:current\",\"build\":{\"target\":\"api-runtime\"," +
            "\"args\":{\"ASPNET_TAG\":\"10.0-noble-upgraded\"}}}}}");
        if (call.EndsWith("--list-runtimes")) {
            Console.WriteLine("Microsoft.NETCore.App 10.0.16 [/shared]");
            string patch = Environment.GetEnvironmentVariable("PATCH") ?? "15";
            Console.WriteLine("Microsoft.AspNetCore.App 10.0." + patch + " [/shared]");
        }
        if (call.Contains(" -f - up ")) File.WriteAllText("pins.json", Console.In.ReadToEnd());
        if (args[0] == "save") File.WriteAllText(args[2], "unexpected export");
        return 0;
    }
}
'''


@unittest.skipUnless(os.name == "nt" and shutil.which("pwsh"), "requires Windows and PowerShell 7")
class WindowsDeploymentTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(tmp.cleanup)
        cls.root = Path(tmp.name)
        cls.env = dict(os.environ, PATH=str(cls.root) + os.pathsep + os.environ["PATH"],
                       DOCKER_HOST="npipe:////./pipe/pf-test-missing", NETWORK_MODE="bridge")
        cls.env.pop("ASPNET_TAG", None)
        subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                        "Add-Type -TypeDefinition $env:DOUBLE -OutputType ConsoleApplication "
                        "-OutputAssembly .\\docker.exe -ErrorAction Stop"],
                       cwd=cls.root, env=dict(cls.env, DOUBLE=DOCKER), check=True)
        for name in ("global.json", "scripts/deploy-docker.ps1", "scripts/dotnet-sdk.ps1",
                     "scripts/registry/runtime_preflight.ps1", "scripts/registry/runtime_preflight.py",
                     "scripts/registry/printfarmer_registry.py", "scripts/registry/upgraded_bases.py"):
            dest = cls.root / name
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / name, dest)
        (cls.root / "scripts/docker").mkdir()
        (cls.root / "scripts/docker/build-base-images.ps1").write_text(
            'param($CacheDir)\nWrite-Output "build progress"\nexit 0\n')
        (cls.root / "scripts/compose-generator.ps1").write_text(
            'Set-Content docker-compose.yml "services: {}"\n')

    def deploy(self, *args, cache="present"):
        log = self.root / "docker.calls"
        log.write_text("")
        result = subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-File",
                                 "scripts/deploy-docker.ps1", "-NonInteractive", *args],
                                cwd=self.root, env=dict(self.env, CACHE=cache), timeout=30,
                                capture_output=True, encoding="utf-8", errors="replace")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Runtime preflight failed", result.stdout + result.stderr)
        self.assertNotIn(" up ", log.read_text())
        return result.stdout

    def test_missing_inspect_with_json_output_does_not_select_upgraded_base(self):
        for cache, suffix in (("absent", ""), ("present", "-upgraded")):
            with self.subTest(cache=cache):
                self.deploy(cache=cache)
                tag = next(line for line in (self.root / ".env").read_text().splitlines()
                           if line.startswith("ASPNET_TAG="))
                self.assertEqual(tag, "ASPNET_TAG=10.0-noble" + suffix)

    def test_prepare_offline_rejects_stale_cache_even_with_builder_stdout(self):
        output = self.deploy("-PrepareOffline")
        self.assertIn("build progress", output)
        self.assertNotIn("All offline materials prepared", output)
        self.assertFalse(list(self.root.rglob("*.tar")))
        self.assertNotIn("save ", (self.root / "docker.calls").read_text())

    def test_missing_api_checks_cached_upgraded_image_before_build(self):
        self.deploy(cache="base-only")
        calls = (self.root / "docker.calls").read_text()
        self.assertIn("aspnet:10.0-noble-upgraded --list-runtimes", calls)
        self.assertNotIn(" build api", calls)

    def test_redeploy_starts_the_probed_id_after_preflight(self):
        (self.root / ".deploy-config").write_text("ARCHITECTURE=microservices\nDB_PROVIDER=postgresql\n")
        (self.root / ".env").write_text("")
        log = self.root / "docker.calls"
        log.write_text("")
        subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-File", "scripts/deploy-docker.ps1",
                        "-Redeploy"], cwd=self.root, env=dict(self.env, PATCH="16"), timeout=30,
                       capture_output=True, check=True)
        calls = log.read_text()
        identity = "sha256:" + "a" * 64
        self.assertLess(calls.index(identity + " --list-runtimes"), calls.index("compose down"))
        self.assertLess(calls.index("compose down"), calls.index("-f - up -d --no-build --pull never"))
        pins = json.loads((self.root / "pins.json").read_text())
        self.assertEqual(pins["services"]["api"]["image"], identity)
