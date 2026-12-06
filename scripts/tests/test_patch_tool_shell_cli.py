"""scripts/patch-tool-shell.py takes the package id: --id, default racmem."""

import subprocess
import sys
import zipfile
from pathlib import Path

SCRIPT = Path(__file__).resolve().parent.parent / "patch-tool-shell.py"
RIDS = ["win-x64", "win-arm64", "osx-arm64", "linux-x64", "linux-arm64", "linux-musl-x64"]


def _shell(tmp_path, package_id):
    settings = (
        '<?xml version="1.0" encoding="utf-8"?>\n<DotNetCliTool Version="2">\n  <Commands>\n'
        '    <Command Name="%s" />\n  </Commands>\n  <RuntimeIdentifierPackages>\n'
        '    <RuntimeIdentifierPackage RuntimeIdentifier="win-x64" Id="%s.win-x64" />\n'
        "  </RuntimeIdentifierPackages>\n</DotNetCliTool>\n" % (package_id, package_id)
    )
    pkg = tmp_path / "shell.nupkg"
    with zipfile.ZipFile(pkg, "w") as zf:
        zf.writestr("DotnetToolSettings.xml", settings)
    return pkg


def _run(*args):
    return subprocess.run([sys.executable, str(SCRIPT), *args], capture_output=True, text=True)


def test_default_id_is_racmem(tmp_path):
    assert _run(str(_shell(tmp_path, "racmem")), *RIDS).returncode == 0


def test_default_id_rejects_a_legacy_shell(tmp_path):
    result = _run(str(_shell(tmp_path, "ai-raccoon")), *RIDS)
    assert result.returncode != 0
    assert "package id mismatch" in result.stderr


def test_id_flag_selects_the_legacy_shell(tmp_path):
    assert _run("--id", "ai-raccoon", str(_shell(tmp_path, "ai-raccoon")), *RIDS).returncode == 0
