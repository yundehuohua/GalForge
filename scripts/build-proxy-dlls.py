"""Builds tiny system-DLL proxy modules used by runtime-key's proxy-DLL mode.

Each proxy exports the same names and ordinals as the real Windows DLL, forwards every
call through a slot resolved from the real DLL (loaded from GALFORGE_PROXY_REAL, a
temp copy with a distinct file name), and loads the native probe DLL named by
GALFORGE_PROXY_PROBE during process initialization.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import tempfile
from pathlib import Path

import pefile


DEFAULT_DLLS = [
    "version.dll",
    "glu32.dll",
    "msacm32.dll",
    "avifil32.dll",
    "winmm.dll",
    "d3d8.dll",
    "d3d9.dll",
    "dinput8.dll",
    "dsound.dll",
    "ddraw.dll",
]


def collect_exports(path: Path) -> list[tuple[int, str | None]]:
    pe = pefile.PE(str(path), fast_load=True)
    pe.parse_data_directories(
        directories=[pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_EXPORT"]]
    )
    entries: list[tuple[int, str | None]] = []
    for symbol in pe.DIRECTORY_ENTRY_EXPORT.symbols:
        if not symbol.ordinal:
            continue
        name = symbol.name.decode("ascii") if symbol.name else None
        entries.append((int(symbol.ordinal), name))
    entries.sort()
    return entries


def build_proxy(
    zig: Path,
    arch: str,
    dll_name: str,
    system_dll: Path,
    output_dir: Path,
) -> Path:
    entries = collect_exports(system_dll)
    stem = dll_name.lower()
    base = stem[:-4] if stem.endswith(".dll") else stem
    fallback_pattern = f"{base}.galforge-real*.dll"
    x86 = arch == "x86"
    target = "x86-windows-gnu" if x86 else "x86_64-windows-gnu"
    pointer = 4 if x86 else 8

    thunks: list[str] = []
    def_lines = [f"LIBRARY {dll_name}", "EXPORTS"]
    for index, (ordinal, name) in enumerate(entries):
        symbol = name if name else f"gf_ord_{ordinal}"
        label = f"_{symbol}" if x86 else symbol
        if x86:
            jump = f"jmp *_gf_slots+{index * pointer}"
        else:
            jump = f"jmp *gf_slots+{index * pointer}(%rip)"
        thunks.append(
            f'__asm__(".globl {label}\\n{label}:\\n {jump}\\n");'
        )
        if name:
            def_lines.append(f"    {name} @{ordinal}")
        else:
            def_lines.append(f"    gf_ord_{ordinal} @{ordinal} NONAME")

    descriptions = ",\n".join(
        "    {"
        + (json.dumps(name) if name else "0")
        + f", {ordinal}}}"
        for ordinal, name in entries
    )
    source = f"""#define WIN32_LEAN_AND_MEAN
#include <windows.h>

unsigned long _tls_index = 0;
void* gf_slots[{len(entries)}];

static const struct {{ const char* name; int ordinal; }} gf_exports[{len(entries)}] = {{
{descriptions}
}};

static void gf_resolve(HMODULE module)
{{
    WCHAR realPath[1024];
    DWORD length = GetEnvironmentVariableW(L"GALFORGE_PROXY_REAL", realPath, 1024);
    HMODULE real = 0;
    if (length > 0 && length < 1024)
        real = LoadLibraryW(realPath);
    if (!real)
    {{
        WCHAR modulePath[1024];
        DWORD moduleLength = GetModuleFileNameW(module, modulePath, 1024);
        DWORD slash = moduleLength;
        while (slash > 0 && modulePath[slash - 1] != L'\\\\' && modulePath[slash - 1] != L'/')
            slash--;
        WCHAR pattern[1024];
        const WCHAR suffix[] = L"{fallback_pattern}";
        if (slash > 0 && slash + sizeof(suffix) / sizeof(WCHAR) < 1024)
        {{
            for (DWORD i = 0; i < slash; i++) pattern[i] = modulePath[i];
            for (DWORD i = 0; i <= sizeof(suffix) / sizeof(WCHAR); i++) pattern[slash + i] = suffix[i];
            WIN32_FIND_DATAW found;
            HANDLE search = FindFirstFileW(pattern, &found);
            if (search != INVALID_HANDLE_VALUE)
            {{
                DWORD nameLength = 0;
                while (found.cFileName[nameLength]) nameLength++;
                if (slash + nameLength < 1024)
                {{
                    for (DWORD i = 0; i < nameLength; i++) realPath[slash + i] = found.cFileName[i];
                    realPath[slash + nameLength] = 0;
                    real = LoadLibraryW(realPath);
                }}
                FindClose(search);
            }}
        }}
    }}
    if (!real) return;
    for (int i = 0; i < {len(entries)}; i++)
    {{
        if (gf_exports[i].name)
            gf_slots[i] = (void*)GetProcAddress(real, gf_exports[i].name);
        else
            gf_slots[i] = (void*)GetProcAddress(real, (LPCSTR)(ULONG_PTR)gf_exports[i].ordinal);
    }}
}}

{chr(10).join(thunks)}

BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, LPVOID reserved)
{{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH)
    {{
        gf_resolve(module);
        WCHAR probePath[1024];
        DWORD length = GetEnvironmentVariableW(L"GALFORGE_PROXY_PROBE", probePath, 1024);
        if (length > 0 && length < 1024)
            LoadLibraryW(probePath);
    }}
    return TRUE;
}}
"""

    with tempfile.TemporaryDirectory(prefix="galforge-proxy-") as temp:
        temp_path = Path(temp)
        c_path = temp_path / f"{base}.c"
        def_path = temp_path / f"{base}.def"
        c_path.write_text(source, encoding="ascii")
        def_path.write_text("\n".join(def_lines) + "\n", encoding="ascii")
        output_dir.mkdir(parents=True, exist_ok=True)
        output = output_dir / dll_name
        zig_dir = zig.parent
        command = [
            str(zig),
            "cc",
            "-target",
            target,
            "-shared",
            "-O2",
            "-nostdlib",
            "-Wl,--entry,DllMain",
            "-Wl,--gc-sections",
            "-Wl,--strip-all",
            "-isystem",
            str(zig_dir / "lib" / "libc" / "include" / "any-windows-any"),
            "-o",
            str(output),
            str(c_path),
            str(def_path),
            "-lkernel32",
        ]
        result = subprocess.run(command, capture_output=True, text=True)
        if result.returncode != 0:
            raise RuntimeError(
                f"zig failed for {dll_name} ({arch}):\n{result.stdout}\n{result.stderr}"
            )
        for suffix in (".pdb", ".lib"):
            sidecar = output.with_suffix(suffix)
            if sidecar.exists():
                sidecar.unlink()
        return output


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--zig", required=True, help="Path to a full zig executable")
    parser.add_argument("--arch", choices=["x86", "x64"], required=True)
    parser.add_argument("--system-dir", help="Directory containing the real DLLs")
    parser.add_argument("--output", required=True, help="Output directory")
    parser.add_argument("--names", nargs="*", default=DEFAULT_DLLS)
    args = parser.parse_args()

    if args.system_dir:
        system_dir = Path(args.system_dir)
    elif args.arch == "x86":
        system_dir = Path(os.environ.get("WINDIR", r"C:\Windows")) / "SysWOW64"
    else:
        system_dir = Path(os.environ.get("WINDIR", r"C:\Windows")) / "System32"

    output_dir = Path(args.output)
    for name in args.names:
        real = system_dir / name
        if not real.exists():
            print(f"skip {name}: {real} not found")
            continue
        built = build_proxy(Path(args.zig), args.arch, name, real, output_dir)
        print(f"{built} ({built.stat().st_size} bytes)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
