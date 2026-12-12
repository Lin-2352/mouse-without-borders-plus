//! Thin RAII wrappers over libopus: 48 kHz stereo, OPUS_APPLICATION_AUDIO (matches the Concentus settings).
use audiopus_sys as sys;
use std::os::raw::c_int;

pub const RATE: i32 = 48000;
pub const CHANNELS: i32 = 2;

pub struct Encoder(*mut sys::OpusEncoder);
pub struct Decoder(*mut sys::OpusDecoder);

impl Encoder {
    /// Err carries the (negative) libopus error code.
    pub fn new(bitrate: i32, loss_pct: i32) -> Result<Self, i32> {
        let mut err: c_int = 0;
        let p = unsafe {
            sys::opus_encoder_create(
                RATE,
                CHANNELS,
                sys::OPUS_APPLICATION_AUDIO as c_int,
                &mut err,
            )
        };
        if p.is_null() || err != sys::OPUS_OK as c_int {
            return Err(if err < 0 { err } else { sys::OPUS_ALLOC_FAIL });
        }
        let enc = Self(p); // Drop frees it if a ctl below fails
        for (req, val) in [
            (sys::OPUS_SET_BITRATE_REQUEST, bitrate),
            (sys::OPUS_SET_INBAND_FEC_REQUEST, 1),
            (sys::OPUS_SET_PACKET_LOSS_PERC_REQUEST, loss_pct),
        ] {
            let rc = unsafe { sys::opus_encoder_ctl(enc.0, req as c_int, val as c_int) };
            if rc != sys::OPUS_OK as c_int {
                return Err(rc);
            }
        }
        Ok(enc)
    }

    /// Encodes interleaved `pcm` (frame = len / 2 samples per channel) into `out`; returns bytes written.
    pub fn encode(&mut self, pcm: &[i16], out: &mut [u8]) -> Result<usize, i32> {
        let n = unsafe {
            sys::opus_encode(
                self.0,
                pcm.as_ptr(),
                (pcm.len() / CHANNELS as usize) as c_int,
                out.as_mut_ptr(),
                out.len().min(c_int::MAX as usize) as i32,
            )
        };
        if n < 0 { Err(n) } else { Ok(n as usize) }
    }
}

impl Drop for Encoder {
    fn drop(&mut self) {
        unsafe { sys::opus_encoder_destroy(self.0) }
    }
}

impl Decoder {
    pub fn new() -> Result<Self, i32> {
        let mut err: c_int = 0;
        let p = unsafe { sys::opus_decoder_create(RATE, CHANNELS, &mut err) };
        if p.is_null() || err != sys::OPUS_OK as c_int {
            return Err(if err < 0 { err } else { sys::OPUS_ALLOC_FAIL });
        }
        Ok(Self(p))
    }

    /// Empty `pkt` means packet-loss concealment. Returns samples per channel.
    pub fn decode(&mut self, pkt: &[u8], fec: bool, pcm: &mut [i16]) -> Result<usize, i32> {
        let data = if pkt.is_empty() {
            std::ptr::null()
        } else {
            pkt.as_ptr()
        };
        let n = unsafe {
            sys::opus_decode(
                self.0,
                data,
                pkt.len() as i32,
                pcm.as_mut_ptr(),
                (pcm.len() / CHANNELS as usize) as c_int,
                fec as c_int,
            )
        };
        if n < 0 { Err(n) } else { Ok(n as usize) }
    }
}

impl Drop for Decoder {
    fn drop(&mut self) {
        unsafe { sys::opus_decoder_destroy(self.0) }
    }
}
