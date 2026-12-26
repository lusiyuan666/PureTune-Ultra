"""Windows x64, standard Python 3.10+ and NumPy. Run with the path to CloudLitePlayer/Shaders/FlowBackdrop.ps.
Renders only to private, offscreen Direct3D 9 surfaces; never calls Present or captures any screen.
Compares raw shader result and an approximation of the 1.2.62 Bgr32 software path, before veil/dither overlays.
"""
import ctypes as c
from ctypes import c_uint as U, c_long as I, c_void_p as P, c_float as F, byref
import hashlib
import json
import sys
from pathlib import Path
import numpy as np
assert c.sizeof(P) == 8

class PP(c.Structure):
    _fields_ = [(k, P if k == 'win' else U) for k in 'w h fmt cnt ms msq swap win windowed z zfmt flags hz interval'.split()]

class Lock(c.Structure):
    _fields_ = [('pitch', I), ('bits', P)]

def method(obj, i, ret, *args):
    ptr = c.cast(obj, c.POINTER(c.POINTER(P))).contents[i]
    return c.WINFUNCTYPE(ret, P, *args)(ptr)

def go(obj, i, sig, *args):
    hr = method(obj, i, I, *sig)(obj, *args)
    if hr < 0:
        raise RuntimeError(f'D3D9 vtable index {i}: HRESULT {hr & 4294967295:08x}')

def release(obj):
    if obj:
        method(obj, 2, U)(obj)

def make_device():
    """HAL device with a private message-only window. Never paint a desktop window."""
    create = c.windll.user32.CreateWindowExW
    create.restype = P
    create.argtypes = [U, c.c_wchar_p, c.c_wchar_p, U, I, I, I, I, P, P, P, P]
    win = create(0, 'Static', '', 0, 0, 0, 1, 1, P(-3), None, None, None)
    assert win
    new = c.windll.d3d9.Direct3DCreate9
    new.argtypes = [U]
    new.restype = P
    api = new(32)
    assert api
    pp = PP(w=1, h=1, cnt=1, swap=1, win=win, windowed=1, interval=2147483648)
    dev = P()
    go(api, 16, [U, U, P, U, P, P], 0, 1, win, 64 | 2048, byref(pp), byref(dev))
    ident = (c.c_char * 1200)()
    go(api, 5, [U, U, P], 0, 0, ident)
    print('HAL', bytes(ident)[512:1024].split(b'\x00', 1)[0].decode('mbcs'), flush=True)
    return (win, api, dev)

def render(dev, ps, w, h, constants, old):
    """Use the same A8R8G8B8 target for the actual shader and the linearly magnified legacy texture."""
    rt = P()
    mem = P()
    tex = P()
    go(dev, 28, [U, U, U, U, U, I, P, P], w, h, 21, 0, 0, 0, byref(rt), None)
    go(dev, 36, [U, U, U, U, P, P], w, h, 21, 2, byref(mem), None)
    go(dev, 37, [U, P], 0, rt)
    # D3DFVF_XYZRHW | D3DFVF_TEX1. Use the D3D9 half-pixel offset in draw().
    go(dev, 89, [U], 260)
    for k, v in [(7, 0), (22, 1), (27, 0), (137, 0), (26, 0)]:
        go(dev, 57, [U, U], k, v)

    def draw(native):
        scale = max(w / 1160, h / 740)
        u, v = (0.5, 0.5) if native else (w / scale / 2320, h / scale / 1480)
        vertices = np.array([(i * w - 0.5, j * h - 0.5, 0, 1, 0.5 + (2 * i - 1) * u, 0.5 + (2 * j - 1) * v) for i, j in [(0, 0), (1, 0), (0, 1), (1, 1)]], dtype='f')
        go(dev, 41, [])
        go(dev, 83, [U, U, P, U], 5, 2, vertices.ctypes.data, 24)
        go(dev, 42, [])
        go(dev, 32, [P, P], rt, mem)
        lock = Lock()
        go(mem, 13, [P, P, U], byref(lock), None, 16)
        try:
            arr = np.ctypeslib.as_array((c.c_ubyte * (h * lock.pitch)).from_address(lock.bits)).reshape(h, lock.pitch)
            return arr[:, :4 * w].reshape(h, w, 4)[:, :, 2::-1].copy()
        finally:
            go(mem, 14, [])
    go(dev, 107, [P], ps)
    go(dev, 109, [U, P, U], 0, constants.ctypes.data, len(constants))
    native = draw(True)
    changes = int(np.count_nonzero(np.any(native != draw(True), axis=2)))
    go(dev, 107, [P], None)
    # A8R8G8B8 with clamped, bilinear min/mag filtering for the old 290 x 185 buffer.
    go(dev, 23, [U, U, U, U, U, U, P, P], 290, 185, 1, 0, 21, 1, byref(tex), None)
    lock = Lock()
    go(tex, 19, [U, P, P, U], 0, byref(lock), None, 0)
    arr = np.ctypeslib.as_array((c.c_ubyte * (185 * lock.pitch)).from_address(lock.bits)).reshape(185, lock.pitch)
    dst = arr[:, :290 * 4].reshape(185, 290, 4)
    dst[:, :, :3] = old[:, :, ::-1]
    dst[:, :, 3] = 255
    go(tex, 20, [U], 0)
    go(dev, 65, [U, P], 0, tex)
    for k, v in [(1, 3), (2, 3), (5, 2), (6, 2)]:
        go(dev, 69, [U, U, U], 0, k, v)
    go(dev, 67, [U, U, U], 0, 1, 2)
    previous = draw(False)
    go(dev, 65, [U, P], 0, None)
    release(tex)
    release(mem)
    release(rt)
    return (native, previous, changes)
if __name__ == '__main__' and '--smoke' in sys.argv:
    win, api, dev = make_device()
    ps = P()
    go(dev, 106, [P, P], Path(sys.argv[1]).read_bytes(), byref(ps))
    constants = np.zeros((11, 4), 'f')
    constants[0, :3] = [75, 25, 11]
    constants[9, :2] = [1160, 740]
    constants[10, :2] = [1920, 1080]
    a, b, cnt = render(dev, ps, 1920, 1080, constants, np.broadcast_to(np.array([51, 77, 123], 'B'), (185, 290, 3)))
    print(a[0, 0], b[0, 0], cnt)
    release(ps)
    release(dev)
    release(api)
    c.windll.user32.DestroyWindow(P(win))
    sys.exit(0)

def random_dotnet(seed):
    """Seeded .NET 10 System.Random compatibility generator for BackdropDither.cs."""
    m = 2147483647
    v = [0] * 56
    mj = 161803398 - seed
    v[55] = mj
    mk = 1
    for i in range(1, 55):
        k = 21 * i % 55
        v[k] = mk
        mk = (mj - mk) % m
        mj = v[k]
    for _ in range(4):
        for i in range(1, 56):
            v[i] = (v[i] - v[1 + (i + 30) % 55]) % m
    a = 0
    b = 21
    while True:
        a = a % 55 + 1
        b = b % 55 + 1
        val = v[a] - v[b]
        if val == m:
            val -= 1
        if val < 0:
            val += m
        v[a] = val
        yield (val / m)

def thresholds():
    rng = random_dotnet(2026)
    t = np.zeros((128, 128), 'f')
    for y in range(0, 128, 4):
        for x in range(0, 128, 4):
            a = int(next(rng) * 64)
            b = 64 + int(next(rng) * 64)
            values = [a, b, 255 - b, 255 - a]
            for i in range(3):
                j = i + int(next(rng) * (4 - i))
                values[i], values[j] = (values[j], values[i])
            if y == 0 and x == 0:
                assert values == [245, 10, 82, 173]
            if y == 0 and x == 4:
                assert values == [251, 149, 106, 4]
            for j in range(4):
                for i in range(4):
                    t[y + j, x + i] = values[j ^ (i & 1) << 1 ^ i >> 1]
    return (np.tile(t, (2, 3))[:185, :290] + 0.5) / 256

def params(w, h, dim):
    """AppearanceChecks.cs dark fixture and a low-contrast dark variant. Register rows c0 through c10."""
    a = np.zeros((11, 4), 'f')
    a[0, :3] = [16, 12, 23]
    rgb = np.array([[38, 28, 42], [29, 41, 59], [44, 35, 27], [35, 24, 55]] if dim else [[215, 60, 132], [60, 82, 230], [238, 143, 73], [190, 65, 215]], 'f')
    a[1:5, :3] = (rgb - a[0, :3]) * (np.array([205, 185, 170, 155], 'f')[:, None] / 255 * 0.51)
    a[5:9, :3] = [[270, 230, 1 / 186], [820, 480, 1 / 174], [480, 560, 1 / 153], [630, 170, 1 / 140]]
    a[9, :2] = np.array([w, h]) / max(w / 1160, h / 740)
    a[10, :2] = (w, h)
    return a

def reference(w, h, a):
    """Unquantized dark-tone Gaussian reference in 8-bit channel units, at pixel centers."""
    x = (np.arange(w, dtype='f') + 0.5 - w / 2) * (a[9, 0] / w) + 580
    y = (np.arange(h, dtype='f') + 0.5 - h / 2) * (a[9, 1] / h) + 370
    shade = (0.16 + 0.17 * (y / 740 - 0.46) ** 2)[:, None]
    glow = np.zeros((h, w, 3), 'f')
    for k in range(4):
        cx, cy, inv = a[k + 5, :3]
        g = np.exp(-0.5 * ((y - cy) * inv) ** 2)[:, None] * np.exp(-0.5 * ((x - cx) * inv) ** 2)
        for i in range(3):
            glow[:, :, i] += a[k + 1, i] * g
    for i, s in enumerate((7, 9, 15)):
        glow[:, :, i] = (a[0, i] + glow[:, :, i]) * (1 - shade) + s * shade
    return glow

def stats(img, ref):
    """Absolute errors of patch means and horizontal/vertical share of pixels in RGB runs of length >=8."""
    h, w = img.shape[:2]
    d = img - ref
    result = {}
    for n in (8, 16):
        v = d[:h // n * n, :w // n * n].reshape(h // n, n, w // n, n, 3).mean((1, 3))
        result[f'patch{n}_rmse'] = round(float(np.sqrt(np.mean(v * v))), 5)
        result[f'patch{n}_abs_p95'] = round(float(np.quantile(np.abs(v), 0.95)), 5)
    result['pixel_abs_max'] = round(float(np.max(np.abs(d))), 4)
    result['pixel_bias'] = round(float(np.mean(d)), 5)
    streaks = []
    for axis in (0, 1):
        arr = img.swapaxes(0, axis)
        changed = np.any(arr[:, 1:] != arr[:, :-1], axis=2)
        lengths = np.diff(np.r_[np.nonzero(np.column_stack((np.ones(len(arr), bool), changed)).ravel())[0], h * w])
        streaks.append(float(lengths[lengths >= 8].sum()) / (h * w))
    result['flat8_pixel_share_pct'] = round(50 * sum(streaks), 4)
    return result

def check_dark_ramp(dev, ps):
    """Full-resolution dark teal gradient near the foot of the 4K lyrics view."""
    w, h = 3840, 2160
    a = params(w, h, True)
    a[0, :3] = [15, 26, 33]
    a[1:5, :3] = [[2, 12, 17], [4, 6, 8], [14, 35, 18], [0, 15, 3]]
    frame, _, changes = render(dev, ps, w, h, a, np.zeros((185, 290, 3), 'B'))
    # Include the original marked strip and the adjoining rows above and below it.
    area = np.s_[1912:2032, 760:3200]
    residual = reference(w, h, a)
    np.subtract(frame, residual, out=residual)
    luminance = residual @ np.array([0.2126, 0.7152, 0.0722], 'f')
    # The top and bottom pairs in a 4x4 tile can have opposite rounding bias.
    # Test both halves of the screen separately: opposite polarity also cancels
    # in a full-width average. Repeat on the other axis to catch column artefacts.
    max_pair_bias = 0.0
    for field in (luminance, luminance.T):
        rows, cols = field.shape
        pairs = field.reshape(rows // 4, 2, 2, 2, cols // 2).mean((2, 4))
        max_pair_bias = max(max_pair_bias, float(np.abs(pairs[:, 0] - pairs[:, 1]).max()))
    error = luminance[area]
    rms = float(np.sqrt(np.mean(error ** 2)))
    # Regular threshold patterns can repeat in both axes and diagonally.
    peaks = []
    for dy, dx in [(1, 3), (0, 9), (13, 0), (8, 8), (4, 0), (0, 4)]:
        shifted = error[dy:, dx:]
        origin = error[:shifted.shape[0], :shifted.shape[1]]
        peaks.append(abs(float(np.mean(shifted * origin))) / max(rms ** 2, 1e-9))
    texture = error.reshape(15, 8, 305, 8).std((1, 3))
    variation = float(texture.std()) / max(float(texture.mean()), 1e-9)
    row_step = float(np.abs(np.diff(error.mean(1))).max())
    print(json.dumps(dict(fixture='4K dark ramp', changed_pixels=changes, rms=rms,
                          peak=max(peaks), texture_cv=variation, max_row_step=row_step,
                          max_pair_bias=max_pair_bias)), flush=True)
    return (changes == 0 and 0.30 < rms < 0.48 and max(peaks) < 0.08
            and variation < 0.15 and row_step < 0.08 and max_pair_bias < 0.055)


def check(src):
    bytecode = Path(src).read_bytes()
    print('shader', hashlib.sha256(bytecode).hexdigest(), flush=True)
    win, api, dev = make_device()
    ps = P()
    go(dev, 106, [P, P], bytecode, byref(ps))
    threshold = thresholds()
    ok = True
    try:
        a = params(1920, 1080, True)
        a[0, :3] = [7, 9, 15]
        a[1:5, :] = 0
        flat, known, diff = render(dev, ps, 1920, 1080, a, np.zeros((185, 290, 3), 'B') + 84)
        flat_errors = int(np.count_nonzero(np.any(flat != a[0, :3], axis=2)))
        print('constant_color_changed_pixels', flat_errors)
        if not np.all(known == 84) or diff or flat_errors:
            ok = False
        del flat, known
        if not check_dark_ramp(dev, ps):
            ok = False
        for dim in [True, False]:
            small = reference(290, 185, params(290, 185, dim))
            old = np.floor(small + threshold[:, :, None]).clip(0, 255).astype('B')
            for w, h in [(1920, 1080), (3840, 2160)]:
                a = params(w, h, dim)
                new, prev, changes = render(dev, ps, w, h, a, old)
                ref = reference(w, h, a)
                prior = stats(prev, ref)
                actual = stats(new, ref)
                print(json.dumps(dict(fixture='dim' if dim else 'color', size=f'{w}x{h}', changed_pixels=changes, previous=prior, shader=actual)), flush=True)
                # A lit ramp adds at most 0.36 levels beyond ordinary rounding.
                # Bound patch error and bias as well as individual samples.
                if (changes or actual['pixel_abs_max'] > 1.361 or abs(actual['pixel_bias']) > 0.003
                        or actual['patch8_rmse'] > min(0.035, prior['patch8_rmse'] * 0.5)
                        or actual['flat8_pixel_share_pct'] >= prior['flat8_pixel_share_pct'] * 0.5):
                    ok = False
                del new, prev, ref
    finally:
        release(ps)
        release(dev)
        release(api)
        c.windll.user32.DestroyWindow(P(win))
    if not ok:
        raise RuntimeError('Flow pixel regression')
if __name__ == '__main__':
    if len(sys.argv) < 2:
        raise SystemExit('Usage: python check_flow_gpu.py path/to/FlowBackdrop.ps')
    check(sys.argv[1])
