# SPDX-License-Identifier: GPL-3.0-or-later
"""Specialize the pinned tinyASR float kernel for the i686 build stage only."""
import hashlib
import os
from pathlib import Path
import subprocess

KERNEL_SHA256 = "de5754e3e0113e4f8281048f79108585f848d67fdf232ed46c44ee5830874b84"

# i686 has eight XMM registers. A 2x8 tile uses four SSE accumulators and
# matches one Quant panel, avoiding register spills and per-weight division.
TILE = """// Modified for Fari on 2026-12-17 (GPL-3.0-or-later). i686 SSE2, 2x8 tile.
const NR: usize = 8;"""

# Quant::new guarantees a multiple of 16 weights per group. Read each
# 64-byte block in that format and transpose it into the existing f32
# scratch space. Preserve Quant::at for the original padded tail path.
UNPACK = """        if cols == NR && k != 0 {
            const { assert!(NR == 8 && cfg!(all(target_arch = "x86", target_feature = "sse2"))); }
            let g = self.group;
            let pb = self.panel_bytes();
            let ps = k / g * NR;
            let weights = &self.w[jp * pb..(jp + 1) * pb];
            let scales = &self.s[jp * ps..(jp + 1) * ps];
            let bytes = if self.int4 { g * NR / 2 } else { g * NR };
            for ((packed, out), scale) in weights.chunks_exact(bytes)
                .zip(scratch.chunks_exact_mut(g * NR)).zip(scales.chunks_exact(NR))
            {
                if self.int4 {
                    // The two signed nibbles are eight k-steps apart.
                    // Quant::new already divided their shared scale by 16.
                    for (src, dst) in packed.chunks_exact(64).zip(out.chunks_exact_mut(128)) {
                        for i in 0..8 {
                            for p in 0..8 {
                                let b = src[8 * i + p];
                                dst[p * 8 + i] = (b << 4) as i8 as f32 * scale[i];
                                dst[(p + 8) * 8 + i] = (b & 0xf0) as i8 as f32 * scale[i];
                            }
                        }
                    }
                } else {
                    for (src, dst) in packed.chunks_exact(64).zip(out.chunks_exact_mut(64)) {
                        for i in 0..8 {
                            for p in 0..8 {
                                dst[p * 8 + i] = src[8 * i + p] as i8 as f32 * scale[i];
                            }
                        }
                    }
                }
            }
            return scratch;
        }
"""


def prepare(stage: Path) -> None:
    path = stage / "src/kernels.rs"
    original = path.read_bytes()
    if hashlib.sha256(original).hexdigest() != KERNEL_SHA256:
        raise RuntimeError("Review the i686 kernel for this tinyASR revision")
    source = original.decode("utf-8")
    tile = "const NR: usize = 16;"
    panel = "        let j0 = jp * NR;\n        let cols = NR.min(n - j0);\n"
    if source.count(tile) != 1 or source.count(panel) != 1:
        raise RuntimeError("Expected a single tinyASR tile and Quant panel")
    source = source.replace(tile, TILE).replace(panel, panel + UNPACK)
    path.write_bytes((source + TESTS).encode("utf-8"))


# Run against the very same staged code. Quant::at is the upstream scalar
# reference. Compare bit patterns, including signed zeros and tail padding.
TESTS = """
#[cfg(test)]
mod fari_i686 {
    use super::*;

    #[test]
    fn quant_panels_match_scalar_bits() {
        assert_eq!(NR, 8);
        for int4 in [true, false] {
            let levels = if int4 { 16 } else { 256 };
            for g in [16, 32, 48, 64, 128, 256] {
                for n in [1, 7, 8, 9, 15, 16, 19, 36, 64, 77] {
                    for k in [0, g, 2 * g, 3 * g] {
                        let q = Quant::new(n, k, g, int4,
                            |j, p| {
                                let code = (j * 191 + p * 91 + 23) % levels;
                                (code as i16 - (levels / 2) as i16) as i8
                            },
                            |j, c| (j + c * 71) as f32 * 0.003125);
                        let mut scratch = vec![f32::NAN; k * NR];
                        for jp in 0..n.div_ceil(NR) {
                            let got = Panels::panel(&q, jp, &mut scratch);
                            for p in 0..k {
                                for lane in 0..NR {
                                    let j = jp * NR + lane;
                                    let expected = if j < n {
                                        let (v, s) = q.at(j, p);
                                        v as f32 * s
                                    } else {
                                        0.0
                                    };
                                    assert_eq!(got[p * NR + lane].to_bits(), expected.to_bits(),
                                        "int4={int4} n={n} k={k} g={g} j={j} p={p}");
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
"""


def test_kernel(stage: Path, compiler: Path, flags: list[str], env: dict[str, str]) -> None:
    # Rust's test harness needs unwinding. Keep the release target and
    # optimization settings, and check integer arithmetic for overflow.
    test_flags = flags.copy()
    test_flags[test_flags.index("--crate-type=cdylib")] = "--test"
    test_flags[test_flags.index("panic=abort")] = "overflow-checks=yes"
    exe = stage.parent / "tinyasr-kernel.exe"
    subprocess.run([str(compiler), *test_flags, "-o", str(exe), "src/lib.rs"],
                   cwd=stage, env=env, check=True)
    runner = [] if os.name == "nt" else [env["FARI_TEST_WINE"]]
    for mode in ("0", "1"):
        print(f"Testing i686 tinyASR with TINYASR_INT8={mode}", flush=True)
        subprocess.run([*runner, str(exe), "--test-threads", "1"], cwd=stage,
                       env={**env, "TINYASR_INT8": mode}, check=True)
