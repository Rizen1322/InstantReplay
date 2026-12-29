// Standalone multimedia test. No capture session or GL context.
// zig cc tests/native/OpenGlFramePublication/main.c -lopengl32 -luser32 -o check.exe
#include <assert.h>
#include <stdio.h>
#include "../../../src/native/Aura.GameCaptureHook/gl_capture.h"

static int left, top;
static CURSORINFO sample;
static int signals, calls_to_map, calls_to_unmap;
static BOOL fake_cursor(CURSORINFO *info) { *info = sample; return TRUE; }
static BOOL fake_client(HWND window, POINT *point)
{
    assert(window == (HWND)1);
    point->x -= left;
    point->y -= top;
    return TRUE;
}
static BOOL fake_signal(HANDLE event)
{
    assert(event == (HANDLE)1);
    assert(calls_to_unmap > signals);
    ++signals;
    return TRUE;
}

#define GetCursorInfo fake_cursor
#define ScreenToClient fake_client
#define SetEvent fake_signal
#include "../../../src/native/Aura.GameCaptureHook/gl_capture.c"

static GLenum readiness;
static GLboolean valid;
static uint8_t pixels[16] = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
static aura_game_hook_header *header;
static GLenum APIENTRY wait_for_fence(GLsync fence, GLbitfield flags, uint64_t timeout)
{
    assert(fence != NULL && flags == 0 && timeout == 0);
    return readiness;
}
static void APIENTRY release_fence(GLsync fence) { assert(fence != NULL); }
static void APIENTRY bind_pixel_buffer(GLenum target, GLuint buffer) { assert(target == GL_PIXEL_PACK_BUFFER); }
static void *APIENTRY map(GLenum target, GLenum mode)
{
    assert(readiness == GL_ALREADY_SIGNALED);
    ++calls_to_map;
    return pixels;
}
static GLboolean APIENTRY unmap(GLenum target)
{
    // Slot must still be inaccessible even if glUnmapBuffer is about to fail.
    int64_t next = header->newest_sequence % 3;
    uint8_t *base = (uint8_t *)header + AURA_GAME_HOOK_HEADER_SIZE + next * header->slot_stride;
    assert((((aura_game_hook_frame_slot_header *)base)->sequence_lock & 1) != 0);
    assert(signals == header->frames_published && signals == header->newest_sequence);
    ++calls_to_unmap;
    return valid;
}

int main(void)
{
    _Alignas(8) uint8_t storage[AURA_GAME_HOOK_HEADER_SIZE + 3 * 128] = {0};
    header = (aura_game_hook_header *)storage;
    header->mapping_size = sizeof(storage);
    header->slot_stride = 128;
    aura_hook_ipc ipc = { .header = header, .frame_ready_event = (HANDLE)1 };
    aura_gl_capture_state state = {
        .width = 2, .height = 2, .stride = 8, .byte_count = 16, .route_epoch = 8,
        .pending_count = 3, .bind_buffer = bind_pixel_buffer, .map_buffer = map, .unmap_buffer = unmap,
        .client_wait_sync = wait_for_fence, .delete_sync = release_fence
    };
    for (int i = 0; i < 3; ++i) {
        // Same HWND. A move of 100 pixels, then return to the windowed client origin.
        left = i == 1 ? 100 : 0;
        top = i == 1 ? 100 : 0;
        sample.flags = CURSOR_SHOWING;
        sample.hCursor = (HCURSOR)(uintptr_t)(42 + i);
        sample.ptScreenPos = (POINT){left + (i & 1), top + (i >> 1)};
        state.cursors[i] = sample_frame_cursor((HWND)1);
        state.issue_100ns[i] = 100 + i;
        state.fences[i] = (GLsync)1;
    }
    sample.flags = 0;
    assert(!sample_frame_cursor((HWND)1).visible);
    readiness = GL_TIMEOUT_EXPIRED;
    aura_gl_capture_result result = AURA_GL_CAPTURE_SKIPPED;
    for (int i = 0; i < 2; ++i) assert(!try_drain_oldest_pbo(&ipc, &state, &result));
    assert(!calls_to_map && !calls_to_unmap && !signals);
    assert(state.pending_count == 3 && !header->frames_dropped);

    readiness = GL_ALREADY_SIGNALED;
    valid = GL_TRUE;
    for (int i = 0; i < 3; ++i) {
        assert(try_drain_oldest_pbo(&ipc, &state, &result));
        assert(result == AURA_GL_CAPTURE_PUBLISHED);
        assert(signals == i + 1);
        uint8_t *base = storage + AURA_GAME_HOOK_HEADER_SIZE + i * 128;
        aura_game_hook_frame_slot_header *slot = (aura_game_hook_frame_slot_header *)base;
        assert(slot->frame_sequence == i + 1 && !(slot->sequence_lock & 1));
        assert(slot->timestamp_100ns == 100 + i && slot->cursor_visible);
        assert(slot->cursor_client_x == (i & 1) && slot->cursor_client_y == (i >> 1));
        assert(slot->cursor_handle == (uint32_t)(42 + i));
        assert(base[AURA_GAME_HOOK_SLOT_HEADER_SIZE] == 9);
        assert(base[AURA_GAME_HOOK_SLOT_HEADER_SIZE + 8] == 1);
    }

    state.pending_count = 2;
    state.fences[0] = state.fences[1] = (GLsync)1;
    valid = GL_FALSE;
    assert(try_drain_oldest_pbo(&ipc, &state, &result));
    assert(result == AURA_GL_CAPTURE_FAILED && header->frames_dropped == 1);
    assert(signals == 3 && header->frames_published == 3 && header->newest_sequence == 3);
    readiness = GL_WAIT_FAILED;
    assert(try_drain_oldest_pbo(&ipc, &state, &result));
    assert(result == AURA_GL_CAPTURE_FAILED && header->frames_dropped == 2);
    assert(signals == 3 && calls_to_map == 4 && calls_to_unmap == 4);
    assert(state.pending_count == 0);
    puts("PASS: delayed PBO readiness, cursor metadata, GL wait failure, invalid unmap and publication order");
    return 0;
}
