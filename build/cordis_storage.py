"""D-20. Keep the exact platform-specific directory tests distinct from passed checks."""
import sys

_OWNER = "Longe.LocalStorage.Tests.OwnerOnlyPathTests."
_LINUX = {
    _OWNER + "Linux_restrictive_creation_checks_procfd_authority_on_older_kernels":
        "Linux procfs directory protection",
    _OWNER + "Linux_restrictive_creation_normalization_never_chmods_a_symlink_target":
        "Linux restrictive directory symlink protection",
}
_MACOS = {
    _OWNER + "MacOS_missing_directory_below_the_trusted_tmp_symlink_is_created_owner_only":
        "macOS trusted /tmp symlink directory creation",
}


def directory_exclusions():
    if sys.platform == "darwin":
        return _LINUX
    if sys.platform == "linux":
        return _MACOS
    raise ValueError(f"Unsupported directory test platform: {sys.platform}")


def check_directory_tests(results):
    """Require one result per case, including those that cannot run on this OS."""
    excluded = directory_exclusions()
    for name in _LINUX.keys() | _MACOS.keys():
        expected = "NotExecuted" if name in excluded else "Passed"
        outcomes = [r.get("outcome") for r in results if r.get("testName") == name]
        if outcomes != [expected]:
            raise ValueError(f"{name}: expected {expected}, got {outcomes}")
