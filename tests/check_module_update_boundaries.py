"""Verify update boundary decisions in reader-only executables built in a private fixture."""
from pathlib import Path
from hashlib import sha256
import os
import subprocess
import tempfile

def run(work):
    root = work / "modules"
    (root / "group/child").mkdir(parents=True)
    outside = work / "outside"
    (outside / "nested").mkdir(parents=True)
    sentinel = outside / "keep.txt"
    sentinel.write_bytes(b"keep")
    junction = root / "linked"
    source = Path(__file__).resolve().parents[1] / "src/dotNet/Plugins"
    guard = (source / "ModuleUpdateDirectories.cs").read_text(encoding="utf-8-sig")
    host = (source / "ModuleHostSelfTest.cs").read_text(encoding="utf-8-sig")

    def section(s, first, after):
        return s[s.index(first):s.index(after, s.index(first))]

    # The read-only program contains the production decision, handle inspection and disposal,
    # and the exact two assertions from the host. Exclude the update and recovery operations.
    reader = guard[:guard.index("        internal static void RequireName")]
    reader += section(guard, "        internal static void RequireDirectChild", "        internal void Move")
    reader += guard[guard.index("        public void Dispose()"):]
    create = section(reader, "                if (handle == null && create)", "                if (handle == null) return false;")
    reader = reader.replace(create, '                if (create) throw new InvalidOperationException("Reader cannot create directories.");\n')
    checks = section(host, "        private static bool UpdateBoundaryDecisions", "        private static bool UpdatePathBoundaries")
    program = "using DesktopAICompanion.Plugins;\n" + reader + "\ninternal static class Probe {\n" + checks + """
        private static bool Check(StringBuilder sb, string name, bool ok) {
            sb.AppendLine((ok ? "PASS: " : "FAIL: ") + name);
            return ok;
        }
        public static int Main(string[] args) {
            var report = new StringBuilder();
            bool ok = UpdateBoundaryDecisions(report, args[0], args[1], args[2]);
            Console.Write(report);
            return ok ? 0 : 1;
        }
    }
    """
    if any(op in program for op in ("Directory.Move(", "Directory.Delete(", "File.Delete(", "Directory.CreateDirectory(", "File.Write")):
        raise RuntimeError("Unexpected write operation in reader")
    parent = "string.Equals(Path.GetDirectoryName(path), parent, StringComparison.Ordinal)"
    kinds = "(FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory"
    variants = [
        ("baseline", None, None, None),
        ("parent", parent, "path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.Ordinal)", "F-B13 EXACT_UPDATE_PARENT"),
        ("attributes", kinds, "FileAttributes.Directory) != FileAttributes.Directory", "F-B13 REFUSE_UPDATE_JUNCTION"),
    ]
    subprocess.run([str(Path(os.environ["SystemRoot"]) / "System32/cmd.exe"), "/d", "/c",
                    "mklink", "/J", r"modules\linked", "outside"], cwd=work, check=True)
    try:
        for name, old, new, expected in variants:
            folder = work / name
            folder.mkdir()
            case = program
            if old:
                if case.count(old) != 1:
                    raise ValueError("Ambiguous or missing source for " + name)
                case = case.replace(old, new)
            (folder / "Program.cs").write_text(case, encoding="utf-8")
            project = folder / "Probe.csproj"
            project.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0-windows</TargetFramework><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>', encoding="utf-8")
            (folder / "NuGet.Config").write_text("<configuration><packageSources><clear/></packageSources></configuration>", encoding="utf-8")
            proc = subprocess.run(["dotnet", "run", "--project", str(project), "-c", "Release", "--disable-build-servers", "--",
                                   str(root), str(junction), str(sentinel)], capture_output=True, text=True)
            print(name, proc.stdout, proc.stderr, flush=True)
            marks = [line for line in proc.stdout.splitlines() if line.startswith(("PASS: ", "FAIL: "))]
            failures = [line[6:] for line in marks if line.startswith("FAIL: ")]
            if proc.returncode != int(expected is not None) or len(marks) != 2 or failures != ([expected] if expected else []):
                raise SystemExit("Unexpected reader result: " + name)
            print("Reader SHA-256", sha256((folder / "bin/Release/net10.0-windows/Probe.dll").read_bytes()).hexdigest(), flush=True)
    finally:
        if not (os.lstat(junction).st_file_attributes & 0x400):
            raise RuntimeError("Unexpected fixture junction type")
        os.rmdir(junction)
    if sentinel.read_bytes() != b"keep":
        raise RuntimeError("Sentinel changed")
    print("Both controls fired separately; sentinel retained.")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="module-update-boundaries-") as scratch:
        run(Path(scratch))
