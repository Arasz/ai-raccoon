"""package_verify: VERSION lookup, RID detection, nupkg entry checks (hermetic; no dotnet)."""

import hashlib
import io
import zipfile

import pytest

import bundle
import package_verify

CSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <PackageId>ai-raccoon</PackageId>
  </PropertyGroup>
</Project>
"""


def _write_zip(target, entries):
    with zipfile.ZipFile(target, "w") as zf:
        for name, data in entries:
            zf.writestr(name, data)


def _zip_bytes(entries):
    buf = io.BytesIO()
    _write_zip(buf, entries)
    buf.seek(0)
    return buf


def test_read_version_walks_up_to_the_repo_root(tmp_path):
    """The csproj lives at src/AiRaccoon/; VERSION lives at the repo root above it."""
    proj_dir = tmp_path / "src" / "AiRaccoon"
    proj_dir.mkdir(parents=True)
    csproj = proj_dir / "AiRaccoon.csproj"
    csproj.write_text(CSPROJ)
    (tmp_path / "VERSION").write_text("1.0.10\n")
    assert package_verify.read_version(csproj) == "1.0.10"


def test_read_version_missing_file_returns_none(tmp_path):
    csproj = tmp_path / "AiRaccoon.csproj"
    csproj.write_text(CSPROJ)
    assert package_verify.read_version(csproj) is None


@pytest.mark.parametrize(
    "system,machine,expected",
    [
        ("Darwin", "arm64", "osx-arm64"),
        ("Darwin", "x86_64", "osx-x64"),
        ("Linux", "x86_64", "linux-x64"),
        ("Linux", "aarch64", "linux-arm64"),
    ],
)
def test_rid_from_uname_mapping(system, machine, expected):
    assert package_verify.rid_from_uname(system, machine) == expected


def test_rid_from_uname_unknown_machine():
    assert package_verify.rid_from_uname("Linux", "armv7l") is None


def test_detect_rid_prefers_dotnet(monkeypatch):
    monkeypatch.setattr(package_verify, "_dotnet_rid", lambda: "osx-arm64")
    assert package_verify.detect_rid() == "osx-arm64"


def test_detect_rid_falls_back_to_uname(monkeypatch):
    monkeypatch.setattr(package_verify, "_dotnet_rid", lambda: None)
    monkeypatch.setattr(package_verify, "rid_from_uname", lambda system, machine: "linux-x64")
    assert package_verify.detect_rid() == "linux-x64"


def test_detect_rid_failure_exits_1(monkeypatch, capsys):
    monkeypatch.setattr(package_verify, "_dotnet_rid", lambda: None)
    monkeypatch.setattr(package_verify, "rid_from_uname", lambda system, machine: None)
    with pytest.raises(SystemExit) as exc:
        package_verify.detect_rid()
    assert exc.value.code == 1
    assert "cannot determine host RID (dotnet --info unavailable)" in capsys.readouterr().err


_MODEL_ENTRY = "Models/%s/model_fp16.onnx" % bundle.BUNDLED_DIR


def _all_required(overrides=None):
    data = {entry: b"x" for entry in package_verify.REQUIRED_ENTRIES}
    data.update(overrides or {})
    return list(data.items())


def test_required_entries_derive_from_bundle_pins():
    model_dir = "Models/%s/" % bundle.BUNDLED_DIR
    assert package_verify.REQUIRED_ENTRIES == (
        tuple(model_dir + name for name, _url, _sha in bundle.BUNDLED_FILES)
        + (
            model_dir + bundle.BUNDLED_MANIFEST[0],
            model_dir + bundle.BUNDLED_MLX_GRAPH[0],
            "Models/" + bundle.VOCAB_NAME,
        )
    )


def test_missing_entries_none_when_all_present():
    assert package_verify.missing_entries(_zip_bytes(_all_required())) == []


def test_missing_entries_detects_absent_model():
    entries = [(name, data) for name, data in _all_required() if name != _MODEL_ENTRY]
    assert package_verify.missing_entries(_zip_bytes(entries)) == [_MODEL_ENTRY]


def test_missing_entries_requires_exact_names():
    entries = [(name + ".bak" if name == _MODEL_ENTRY else name, data) for name, data in _all_required()]
    assert package_verify.missing_entries(_zip_bytes(entries)) == [_MODEL_ENTRY]


def test_entry_sha256_matches_hashlib_reference():
    data = b"known model bytes for the sha256 test"
    z = _zip_bytes([(_MODEL_ENTRY, data)])
    assert package_verify.entry_sha256(z, _MODEL_ENTRY) == hashlib.sha256(data).hexdigest()


def test_verify_nupkg_reports_missing_entry(tmp_path, capsys):
    nupkg = tmp_path / "ai-raccoon.1.0.10.nupkg"
    _write_zip(nupkg, [("Models/vocab.txt", b"vocab")])
    assert package_verify.verify_nupkg(nupkg, "1.0.10") == 1
    assert "FAIL: %s missing from %s" % (_MODEL_ENTRY, nupkg) in capsys.readouterr().err


def test_verify_nupkg_reports_sha_mismatch_against_bundle_pin(tmp_path, capsys):
    model_data = b"not the real model"
    nupkg = tmp_path / "ai-raccoon.1.0.10.nupkg"
    _write_zip(nupkg, _all_required({_MODEL_ENTRY: model_data}))
    assert package_verify.verify_nupkg(nupkg, "1.0.10") == 1
    captured = capsys.readouterr()
    assert "present in package: %s" % _MODEL_ENTRY in captured.out
    assert "present in package: Models/vocab.txt" in captured.out
    pinned = dict((name, sha) for name, _url, sha in bundle.BUNDLED_FILES)["model_fp16.onnx"]
    expected = "FAIL: %s sha256 mismatch: expected %s, got %s" % (
        _MODEL_ENTRY,
        pinned,
        hashlib.sha256(model_data).hexdigest(),
    )
    assert expected in captured.err


# --- suffix-based matching: a required entry is satisfied by ANY path ending in it (package root
# or tools/net11.0/<rid>/…), and it is a failure for it to be packed more than once anywhere. ---


def test_entries_matching_finds_every_path_ending_in_the_suffix():
    suffix = "Models/x/model.bin"
    z = _zip_bytes([(suffix, b"data"), ("tools/net11.0/osx-arm64/" + suffix, b"data"), ("Models/other.txt", b"nope")])
    assert package_verify.entries_matching(z, suffix) == [suffix, "tools/net11.0/osx-arm64/" + suffix]


def test_missing_entries_satisfied_by_a_rid_scoped_copy_alone(monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    z = _zip_bytes([("tools/net11.0/osx-arm64/Models/x/model.bin", b"data")])
    assert package_verify.missing_entries(z) == []


def test_missing_entries_still_reports_absent_suffix(monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    z = _zip_bytes([("Models/x/other.bin", b"data")])
    assert package_verify.missing_entries(z) == ["Models/x/model.bin"]


def test_duplicate_entries_empty_when_packed_exactly_once(monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    z = _zip_bytes([("tools/net11.0/osx-arm64/Models/x/model.bin", b"data")])
    assert package_verify.duplicate_entries(z) == []


def test_duplicate_entries_flags_a_suffix_packed_at_root_and_under_tools(monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    z = _zip_bytes([("Models/x/model.bin", b"data"), ("tools/net11.0/osx-arm64/Models/x/model.bin", b"data")])
    duplicates = package_verify.duplicate_entries(z)
    assert len(duplicates) == 1
    entry, matches = duplicates[0]
    assert entry == "Models/x/model.bin"
    assert sorted(matches) == ["Models/x/model.bin", "tools/net11.0/osx-arm64/Models/x/model.bin"]


def test_verify_nupkg_fails_when_the_bundled_weights_are_packed_twice(tmp_path, capsys, monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    monkeypatch.setattr(package_verify, "_BUNDLED_PINS", (("Models/x/model.bin", hashlib.sha256(b"data").hexdigest()),))
    nupkg = tmp_path / "ai-raccoon.osx-arm64.1.0.10.nupkg"
    _write_zip(nupkg, [("Models/x/model.bin", b"data"), ("tools/net11.0/osx-arm64/Models/x/model.bin", b"data")])
    assert package_verify.verify_nupkg(nupkg, "1.0.10") == 1
    err = capsys.readouterr().err
    assert "Models/x/model.bin" in err
    assert "packed 2 times" in err


def test_verify_nupkg_passes_when_the_bundled_weights_are_packed_exactly_once(tmp_path, monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    monkeypatch.setattr(package_verify, "_BUNDLED_PINS", (("Models/x/model.bin", hashlib.sha256(b"data").hexdigest()),))
    nupkg = tmp_path / "ai-raccoon.osx-arm64.1.0.10.nupkg"
    _write_zip(nupkg, [("tools/net11.0/osx-arm64/Models/x/model.bin", b"data")])
    assert package_verify.verify_nupkg(nupkg, "1.0.10") == 0


def test_verify_no_bundled_weights_passes_for_a_clean_top_level_shim(tmp_path, monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    nupkg = tmp_path / "ai-raccoon.1.0.10.nupkg"
    _write_zip(nupkg, [("tools/net11.0/any/ai-raccoon.dll", b"shim")])
    assert package_verify.verify_no_bundled_weights(nupkg) == 0


def test_verify_no_bundled_weights_fails_when_the_shim_still_carries_a_copy(tmp_path, capsys, monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    nupkg = tmp_path / "ai-raccoon.1.0.10.nupkg"
    _write_zip(nupkg, [("Models/x/model.bin", b"data")])
    assert package_verify.verify_no_bundled_weights(nupkg) == 1
    assert "unexpectedly present" in capsys.readouterr().err


# --- package id is a parameter ----------------------------------------------


def test_verify_nupkg_success_message_names_the_given_package_id(tmp_path, capsys, monkeypatch):
    monkeypatch.setattr(package_verify, "REQUIRED_ENTRIES", ("Models/x/model.bin",))
    monkeypatch.setattr(package_verify, "_BUNDLED_PINS", (("Models/x/model.bin", hashlib.sha256(b"data").hexdigest()),))
    nupkg = tmp_path / "racmem.osx-arm64.1.0.10.nupkg"
    _write_zip(nupkg, [("tools/net11.0/osx-arm64/Models/x/model.bin", b"data")])
    assert package_verify.verify_nupkg(nupkg, "1.0.10", "racmem") == 0
    assert "OK: racmem.1.0.10.nupkg ships" in capsys.readouterr().out


def _fake_pack(monkeypatch, tmp_path, package_id, rid="osx-arm64"):
    """Stub dotnet pack: record argv, drop the nupkgs a real pack would write."""
    calls = []

    def run(argv, check):
        calls.append(argv)
        out = tmp_path / "out"
        out.mkdir(exist_ok=True)
        (out / ("%s.%s.9.9.9.nupkg" % (package_id, rid))).write_bytes(b"rid")
        (out / ("%s.9.9.9.nupkg" % package_id)).write_bytes(b"shell")

    monkeypatch.setattr(package_verify.subprocess, "run", run)
    monkeypatch.setattr(package_verify, "read_version", lambda csproj: "9.9.9")
    monkeypatch.setattr(package_verify, "verify_nupkg", lambda nupkg, version, package_id: 0)
    monkeypatch.setattr(package_verify, "verify_no_bundled_weights", lambda nupkg: 0)
    monkeypatch.setattr(package_verify, "verify_command_stamp", lambda nupkg, command: 0)
    return calls


@pytest.mark.parametrize("package_id", ["racmem", "ai-raccoon"])
def test_pack_and_verify_packs_and_finds_nupkgs_under_the_given_id(tmp_path, monkeypatch, package_id):
    calls = _fake_pack(monkeypatch, tmp_path, package_id)
    assert package_verify.pack_and_verify("x.csproj", "osx-arm64", tmp_path / "out", package_id) == 0
    restore, pack = calls
    assert restore[1] == "restore"
    # A global PackageId reaches every referenced project and makes restore fail with
    # "Ambiguous project name", so restore runs without it and pack reuses the assets.
    assert not any(a.startswith("-p:PackageId") for a in restore)
    assert "--no-restore" in pack
    assert "-p:PackageId=%s" % package_id in pack
    assert "-p:ToolCommandName=%s" % package_id in pack


def test_pack_and_verify_fails_when_the_other_ids_nupkg_was_produced(tmp_path, monkeypatch):
    _fake_pack(monkeypatch, tmp_path, "ai-raccoon")
    assert package_verify.pack_and_verify("x.csproj", "osx-arm64", tmp_path / "out", "racmem") == 1


def _stamped_nupkg(path, commands):
    """A nupkg whose Core assembly carries one ToolCommandName attribute blob per given command."""
    blob = b"MZ" + b"".join(
        b"\x01\x00\x0fToolCommandName" + bytes([len(c)]) + c.encode() + b"\x00\x00" for c in commands)
    with zipfile.ZipFile(path, "w") as zf:
        zf.writestr("tools/net11.0/osx-arm64/AiRaccoon.Core.dll", blob)
    return path


@pytest.mark.parametrize("commands, expected", [
    (["ai-raccoon"], 0),
    (["racmem"], 1),
    ([], 1),
])
def test_verify_command_stamp_accepts_only_the_packages_own_command(tmp_path, commands, expected):
    nupkg = _stamped_nupkg(tmp_path / "p.nupkg", commands)
    assert package_verify.verify_command_stamp(nupkg, "ai-raccoon") == expected


def test_verify_command_stamp_fails_without_the_core_assembly(tmp_path):
    with zipfile.ZipFile(tmp_path / "p.nupkg", "w") as zf:
        zf.writestr("README.md", "x")
    assert package_verify.verify_command_stamp(tmp_path / "p.nupkg", "racmem") == 1


def test_pack_and_verify_fails_on_a_wrong_command_stamp(tmp_path, monkeypatch):
    _fake_pack(monkeypatch, tmp_path, "ai-raccoon")
    monkeypatch.setattr(package_verify, "verify_command_stamp", lambda nupkg, command: 1)
    assert package_verify.pack_and_verify("x.csproj", "osx-arm64", tmp_path / "out", "ai-raccoon") == 1
