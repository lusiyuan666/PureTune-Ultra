"""Regenerate FlowBackdrop.ps on Windows with the system HLSL compiler."""
import ctypes as ct
from pathlib import Path

base = Path(__file__).resolve().parent / "FlowBackdrop.fx"
source = base.read_bytes()
pointer = ct.c_void_p
size = ct.c_size_t
compile_shader = ct.WinDLL("d3dcompiler_47").D3DCompile
compile_shader.argtypes = [ct.c_char_p, size, ct.c_char_p, pointer, pointer,
                           ct.c_char_p, ct.c_char_p, ct.c_uint, ct.c_uint,
                           ct.POINTER(pointer), ct.POINTER(pointer)]
compile_shader.restype = ct.c_long
code, errors = pointer(), pointer()


def blob_bytes(blob):
    vtable = ct.cast(blob, ct.POINTER(ct.POINTER(pointer))).contents
    try:
        address = ct.WINFUNCTYPE(pointer, pointer)(vtable[3])(blob)
        length = ct.WINFUNCTYPE(size, pointer)(vtable[4])(blob)
        return ct.string_at(address, length)
    finally:
        ct.WINFUNCTYPE(ct.c_ulong, pointer)(vtable[2])(blob)


status = compile_shader(source, len(source), base.name.encode(), None, None,
                        b"main", b"ps_3_0", 1 << 15, 0, ct.byref(code), ct.byref(errors))
if errors:
    print(blob_bytes(errors).decode(errors="replace"))
if status < 0:
    raise SystemExit(f"D3DCompile failed {status & 0xffffffff:#010x}")
base.with_suffix(".ps").write_bytes(blob_bytes(code))
