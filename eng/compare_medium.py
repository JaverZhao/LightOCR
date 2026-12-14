"""Record or verify medium OCR output. Use a separate process for each DLL."""
import argparse
import ctypes as c
import json
import os
from pathlib import Path
from statistics import median
from time import perf_counter

from PIL import Image


class Buffer(c.Structure):
    _fields_ = [("data", c.c_void_p), ("length", c.c_size_t)]

    def read(self):
        return c.string_at(self.data, self.length) if self.data else b""


ROOT = Path(__file__).resolve().parents[1]


def samples():
    paragraph = Image.open(ROOT / "tests/ChineseTests/ChineseTests.png").convert("RGBA")
    ticket = Image.open(ROOT / "tests/TestAssets/test_ocr.png").convert("RGBA")
    yield "paragraph", paragraph
    yield "ticket", ticket
    yield "line", paragraph.crop((0, 0, 300, 39))
    yield "padded", paragraph.crop((0, 0, 935, 110))
    yield "blank", Image.new("RGBA", (257, 65), "white")
    yield "large", paragraph.resize((1964, 382))
    yield "partial", ticket.crop((35, 48, 688, 415))


def run(args):
    folder = args.dll.resolve().parent
    with os.add_dll_directory(str(folder)):
        dll = c.CDLL(str(args.dll.resolve()))
    dll.lightocr_free_buffer.argtypes = [Buffer]
    dll.lightocr_free_buffer.restype = None
    cfg = dict(modelDir=(ROOT / "models/onnx_medium").as_posix(),
               detModelOnnx="det/inference.onnx", recModelOnnx="rec/inference.onnx",
               dictPath="ppocrv6_dict.txt", cpuThreads=args.threads,
               confidenceThreshold=args.threshold, detLimitSideLen=960,
               detThreshold=0.2, detBoxThreshold=0.45, detUnclipRatio=1.4,
               detMaxCandidates=3000)
    h, err = c.c_void_p(), Buffer()
    rc = dll.lightocr_create(json.dumps(cfg, ensure_ascii=False).encode(), c.byref(h), c.byref(err))
    if rc:
        raise RuntimeError(err.read())
    results = {}
    try:
        for key, img in samples():
            w, height = img.size
            stride = w * 4 + (28 if key == "padded" else 0)
            pixels = img.tobytes("raw", "BGRA", stride)
            timings = []
            for i in range(args.runs + 1):
                result, err = Buffer(), Buffer()
                start = perf_counter()
                rc = dll.lightocr_recognize_bgra(h, pixels, w, height, stride,
                                                 c.byref(result), c.byref(err))
                timings.append((perf_counter() - start) * 1000)
                try:
                    if rc:
                        raise RuntimeError(err.read())
                    doc = json.loads(result.read())
                finally:
                    dll.lightocr_free_buffer(result)
                    dll.lightocr_free_buffer(err)
                doc.pop("timing", None)
                doc.pop("elapsedMs", None)
                if results.setdefault(key, doc) != doc:
                    raise ValueError(f"{key} changed between runs")
            print(f"{key}: {len(doc['lines'])} lines, first {timings[0]:.0f} ms, "
                  f"median {median(timings[1:]):.0f} ms", flush=True)
    finally:
        dll.lightocr_destroy(h, c.byref(Buffer()))
    return results


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    parser.add_argument("--threads", type=int, default=4)
    parser.add_argument("--threshold", type=float, default=0.55)
    parser.add_argument("--runs", type=int, default=3)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--record", type=Path)
    mode.add_argument("--verify", type=Path)
    args = parser.parse_args()
    actual = run(args)
    if args.record:
        args.record.write_text(json.dumps(actual, ensure_ascii=False, indent=2), encoding="utf-8")
    else:
        expected = json.loads(args.verify.read_text(encoding="utf-8"))
        changed = [k for k in expected.keys() | actual.keys() if expected.get(k) != actual.get(k)]
        if changed:
            raise SystemExit(f"OCR output changed: {changed}")
        print("All text, line order, confidence and coordinates match.")
