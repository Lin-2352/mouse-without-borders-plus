use mwbplus_native::ffi::*;
use std::ptr::{null, null_mut};

fn sine(frame: usize) -> Vec<i16> {
    (0..480)
        .flat_map(|i| {
            let t = (frame * 480 + i) as f64 / 48000.0;
            let s = (12000.0 * (2.0 * std::f64::consts::PI * 440.0 * t).sin()) as i16;
            [s, s]
        })
        .collect()
}

#[test]
fn noop_returns_zero() {
    assert_eq!(mwb_noop(), 0);
}

#[test]
fn roundtrip_produces_frames() {
    unsafe {
        let mut e = null_mut();
        let mut d = null_mut();
        assert_eq!(mwb_opus_enc_new(96000, 10, &mut e), 0);
        assert_eq!(mwb_opus_dec_new(&mut d), 0);
        let mut out = vec![0i16; 960];
        for f in 0..20 {
            let pcm = sine(f);
            let mut pkt = [0u8; 1000];
            let mut w = 0usize;
            assert_eq!(
                mwb_opus_encode(e, pcm.as_ptr(), 960, pkt.as_mut_ptr(), 1000, &mut w),
                0
            );
            assert!(w > 0 && w <= 1000);
            assert_eq!(
                mwb_opus_decode(d, pkt.as_ptr(), w, 0, out.as_mut_ptr(), 960),
                480
            );
        }
        assert!(out.iter().any(|&s| s != 0));
        // PLC: empty packet
        assert_eq!(mwb_opus_decode(d, null(), 0, 0, out.as_mut_ptr(), 960), 480);
        mwb_opus_enc_free(e);
        mwb_opus_dec_free(d);
    }
}

#[test]
fn bad_arguments_return_errors_not_crashes() {
    unsafe {
        let mut e = null_mut();
        let mut d = null_mut();
        assert!(mwb_opus_enc_new(1, 10, &mut e) < 0, "bitrate out of range");
        assert!(mwb_opus_enc_new(96000, 10, null_mut()) < 0);
        assert_eq!(mwb_opus_enc_new(96000, 10, &mut e), 0);
        assert_eq!(mwb_opus_dec_new(&mut d), 0);
        let pcm = sine(0);
        let mut pkt = [0u8; 1000];
        let mut w = 0usize;
        assert!(
            mwb_opus_encode(
                null_mut(),
                pcm.as_ptr(),
                960,
                pkt.as_mut_ptr(),
                1000,
                &mut w
            ) < 0
        );
        assert!(mwb_opus_encode(e, null(), 960, pkt.as_mut_ptr(), 1000, &mut w) < 0);
        assert!(mwb_opus_encode(e, pcm.as_ptr(), 0, pkt.as_mut_ptr(), 1000, &mut w) < 0);
        assert!(mwb_opus_encode(e, pcm.as_ptr(), 960, pkt.as_mut_ptr(), 0, &mut w) < 0);
        assert!(mwb_opus_encode(e, pcm.as_ptr(), 960, pkt.as_mut_ptr(), 1000, null_mut()) < 0);
        // a decoder handle passed as an encoder is rejected by the magic tag
        assert!(
            mwb_opus_encode(
                d as *mut _,
                pcm.as_ptr(),
                960,
                pkt.as_mut_ptr(),
                1000,
                &mut w
            ) < 0
        );
        let mut out = vec![0i16; 960];
        assert!(mwb_opus_decode(null_mut(), pkt.as_ptr(), 10, 0, out.as_mut_ptr(), 960) < 0);
        assert!(
            mwb_opus_decode(d, null(), 10, 0, out.as_mut_ptr(), 960) < 0,
            "len>0 with null ptr"
        );
        assert!(mwb_opus_decode(d, pkt.as_ptr(), 10, 0, null_mut(), 960) < 0);
        assert!(mwb_opus_decode(d, pkt.as_ptr(), 10, 0, out.as_mut_ptr(), 0) < 0);
        mwb_opus_enc_free(null_mut());
        mwb_opus_dec_free(null_mut());
        mwb_opus_enc_free(e);
        mwb_opus_dec_free(d);
    }
}
