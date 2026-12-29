"""Stage the D-99 worker next to a standalone macOS Host, with one shared runtime."""
import filecmp
from pathlib import Path
import shutil


def stage_worker(pr0, publish: Path, worker: Path, *, ready_to_run: bool) -> int:
    if worker.exists() or worker.is_symlink() or not publish.is_dir() or publish.is_symlink():
        raise ValueError("Expected a new worker output and the current Host publish folder")
    worker.mkdir(mode=0o700)
    pr0.run(["dotnet", "publish", "deploy/macos/Longe.BundledWorker/Longe.BundledWorker.csproj",
             "-c", "Release", "-r", "osx-arm64", "--self-contained", "true", "-m:1",
             "-p:ServerGarbageCollection=false", f"-p:PublishReadyToRun={str(ready_to_run).lower()}",
             "-p:TreatWarningsAsErrors=true", "-o", str(worker)])
    for name in ("libhostfxr.dylib", "libhostpolicy.dylib", "libcoreclr.dylib", "System.Private.CoreLib.dll"):
        if (any((root / name).is_symlink() or not (root / name).is_file() for root in (publish, worker)) or
                not filecmp.cmp(publish / name, worker / name, shallow=False)):
            raise RuntimeError(f"Host and worker must share {name}")
    size = 0
    for suffix in ("", ".dll", ".runtimeconfig.json", ".deps.json"):
        name = "Longe.BundledWorker" + suffix
        src, dest = worker / name, publish / name
        if src.is_symlink() or not src.is_file():
            raise RuntimeError(f"Missing worker component {name}")
        with src.open("rb") as source, dest.open("xb") as target:
            shutil.copyfileobj(source, target)
        dest.chmod(0o700 if suffix == "" else 0o600)
        size += dest.stat().st_size
    return size
