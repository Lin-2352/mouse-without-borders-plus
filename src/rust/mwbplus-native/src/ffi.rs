//! C ABI. Every export catches panics and validates pointers/lengths; none can unwind into the caller.
//! Status: 0 ok, <0 error. `mwb_opus_decode` returns samples per channel (>0) on success.
//! Error codes: libopus codes pass through (-1..-7); ours are below.
use crate::opus::{Decoder, Encoder};
use std::panic::{AssertUnwindSafe, catch_unwind};

pub const ERR_NULL: i32 = -1000;
pub const ERR_LEN: i32 = -1001;
pub const ERR_PANIC: i32 = -1002;
pub const ERR_HANDLE: i32 = -1003;

const ENC_MAGIC: u32 = 0x4d57_4245; // "MWBE"
const DEC_MAGIC: u32 = 0x4d57_4244; // "MWBD"
const MIN_BITRATE: i32 = 64_000; // same limits as the managed OpusFrameEncoder
const MAX_BITRATE: i32 = 128_000;

/// Magic first so a wrong-kind (Dec as Enc) handle is detected. Not a defence against arbitrary garbage pointers.
#[repr(C)]
pub struct Enc {
    magic: u32,
    inner: Encoder,
}
#[repr(C)]
pub struct Dec {
    magic: u32,
    inner: Decoder,
}

fn guard(f: impl FnOnce() -> i32) -> i32 {
    catch_unwind(AssertUnwindSafe(f)).unwrap_or(ERR_PANIC)
}

#[unsafe(no_mangle)]
pub extern "C" fn mwb_noop() -> i32 {
    0
}

/// # Safety
/// `out` must be null or valid for a pointer write.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mwb_opus_enc_new(bitrate: i32, loss_pct: i32, out: *mut *mut Enc) -> i32 {
    guard(|| {
        if out.is_null() {
            return ERR_NULL;
        }
        if !(MIN_BITRATE..=MAX_BITRATE).contains(&bitrate) || !(0..=100).contains(&loss_pct) {
            return ERR_LEN;
        }
        match Encoder::new(bitrate, loss_pct) {
            Ok(inner) => {
                unsafe {
                    *out = Box::into_raw(Box::new(Enc {
                        magic: ENC_MAGIC,
                        inner,
                    }))
                };
                0
            }
            Err(e) => e,
        }
    })
}

/// # Safety
/// `h` from `mwb_opus_enc_new`; `pcm` valid for `n` i16; `out` for `cap` bytes; `written` for a write.
/// `n` is the total interleaved sample count (even, non-zero).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mwb_opus_encode(
    h: *mut Enc,
    pcm: *const i16,
    n: usize,
    out: *mut u8,
    cap: usize,
    written: *mut usize,
) -> i32 {
    guard(|| {
        if h.is_null() || pcm.is_null() || out.is_null() || written.is_null() {
            return ERR_NULL;
        }
        if n == 0 || !n.is_multiple_of(2) || n > 1 << 20 || cap == 0 {
            return ERR_LEN;
        }
        let enc = unsafe { &mut *h };
        if enc.magic != ENC_MAGIC {
            return ERR_HANDLE;
        }
        let (pcm, out) = unsafe {
            (
                std::slice::from_raw_parts(pcm, n),
                std::slice::from_raw_parts_mut(out, cap),
            )
        };
        match enc.inner.encode(pcm, out) {
            Ok(w) => {
                unsafe { *written = w };
                0
            }
            Err(e) => e,
        }
    })
}

/// # Safety
/// `h` from `mwb_opus_enc_new` and not used afterwards; null is a no-op.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mwb_opus_enc_free(h: *mut Enc) -> i32 {
    guard(|| {
        if h.is_null() {
            return 0;
        }
        if unsafe { (*h).magic } != ENC_MAGIC {
            return ERR_HANDLE;
        }
        drop(unsafe { Box::from_raw(h) });
        0
    })
}

/// # Safety
/// `out` must be null or valid for a pointer write.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mwb_opus_dec_new(out: *mut *mut Dec) -> i32 {
    guard(|| {
        if out.is_null() {
            return ERR_NULL;
        }
        match Decoder::new() {
            Ok(inner) => {
                unsafe {
                    *out = Box::into_raw(Box::new(Dec {
                        magic: DEC_MAGIC,
                        inner,
                    }))
                };
                0
            }
            Err(e) => e,
        }
    })
}

/// # Safety
/// `h` from `mwb_opus_dec_new`; `pkt` valid for `len` bytes (null with len 0 = loss concealment);
/// `pcm` valid for `cap` i16 (interleaved total, even, non-zero).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mwb_opus_decode(
    h: *mut Dec,
    pkt: *const u8,
    len: usize,
    fec: i32,
    pcm: *mut i16,
    cap: usize,
) -> i32 {
    guard(|| {
        if h.is_null() || pcm.is_null() || (pkt.is_null() && len != 0) {
            return ERR_NULL;
        }
        if cap == 0 || !cap.is_multiple_of(2) || cap > 1 << 20 || len > 1 << 16 {
            return ERR_LEN;
        }
        let dec = unsafe { &mut *h };
        if dec.magic != DEC_MAGIC {
            return ERR_HANDLE;
        }
        let pkt: &[u8] = if len == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(pkt, len) }
        };
        let pcm = unsafe { std::slice::from_raw_parts_mut(pcm, cap) };
        match dec.inner.decode(pkt, fec != 0, pcm) {
            Ok(n) => n as i32,
            Err(e) => e,
        }
    })
}

/// # Safety
/// `h` from `mwb_opus_dec_new` and not used afterwards; null is a no-op.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mwb_opus_dec_free(h: *mut Dec) -> i32 {
    guard(|| {
        if h.is_null() {
            return 0;
        }
        if unsafe { (*h).magic } != DEC_MAGIC {
            return ERR_HANDLE;
        }
        drop(unsafe { Box::from_raw(h) });
        0
    })
}
