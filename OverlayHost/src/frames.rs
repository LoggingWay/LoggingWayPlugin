// A view's frames, read by LoggingWayPlugin/Overlay/Browser/SharedFrameReader.cs. Layout:
//   0  u32 magic "LWOV"
//   4  u32 layout version (1)
//   8  u32 sequence, bumped after each published frame
//   12 u32 index of the buffer holding the newest frame (0 or 1)
//   16 u32 width, height of buffer 0, then 24 u32 width, height of buffer 1
//   64 buffer 0, then buffer 1 at 64 + capacity
// Pixels are straight alpha RGBA, rows tightly packed. Frames alternate buffers, so the reader can copy the newest
// one while the next is written. The frame after that reuses the reader's buffer, so a reader that sees the sequence
// move during its copy drops it and tries again on its next frame

use std::ptr;
use std::sync::atomic::{AtomicU32, Ordering};

use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
use windows_sys::Win32::System::Memory::{
    CreateFileMappingW, FILE_MAP_ALL_ACCESS, MEMORY_MAPPED_VIEW_ADDRESS, MapViewOfFile, PAGE_READWRITE, UnmapViewOfFile,
};

const HEADER: usize = 64;
const MAGIC: u32 = u32::from_le_bytes(*b"LWOV");

pub struct SharedFrames {
    pub name: String,
    pub capacity: usize,
    mapping: HANDLE,
    view: MEMORY_MAPPED_VIEW_ADDRESS,
}

impl SharedFrames {
    pub fn create(name: String, capacity: usize) -> Option<Self> {
        let total = HEADER + capacity * 2;
        let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
        unsafe {
            let mapping = CreateFileMappingW(
                INVALID_HANDLE_VALUE,
                ptr::null(),
                PAGE_READWRITE,
                (total as u64 >> 32) as u32,
                total as u32,
                wide.as_ptr(),
            );
            if mapping.is_null() {
                return None;
            }
            let view = MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, total);
            if view.Value.is_null() {
                CloseHandle(mapping);
                return None;
            }
            let frames = Self { name, capacity, mapping, view };
            frames.header(0).store(MAGIC, Ordering::Relaxed);
            frames.header(1).store(1, Ordering::Relaxed);
            Some(frames)
        }
    }

    fn header(&self, index: usize) -> &AtomicU32 {
        unsafe { &*(self.view.Value as *const AtomicU32).add(index) }
    }

    // Converts Servo's premultiplied RGBA to straight alpha on the way in
    pub fn publish(&self, rgba: &[u8], width: u32, height: u32) {
        let bytes = width as usize * height as usize * 4;
        if bytes > self.capacity || rgba.len() < bytes {
            return;
        }
        let target = self.header(3).load(Ordering::Relaxed) ^ 1;
        unsafe {
            let destination = std::slice::from_raw_parts_mut(
                (self.view.Value as *mut u8).add(HEADER + target as usize * self.capacity),
                bytes,
            );
            for (dst, src) in destination.chunks_exact_mut(4).zip(rgba.chunks_exact(4)) {
                let a = src[3] as u32;
                if a == 0 {
                    dst.copy_from_slice(&[0, 0, 0, 0]);
                } else if a == 255 {
                    dst.copy_from_slice(src);
                } else {
                    for c in 0..3 {
                        dst[c] = ((src[c] as u32 * 255 + a / 2) / a).min(255) as u8;
                    }
                    dst[3] = a as u8;
                }
            }
        }
        self.header(4 + target as usize * 2).store(width, Ordering::Relaxed);
        self.header(5 + target as usize * 2).store(height, Ordering::Relaxed);
        self.header(3).store(target, Ordering::Release);
        self.header(2).fetch_add(1, Ordering::Release);
    }
}

impl Drop for SharedFrames {
    fn drop(&mut self) {
        unsafe {
            UnmapViewOfFile(self.view);
            CloseHandle(self.mapping);
        }
    }
}
