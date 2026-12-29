// Проверка без GPU, запуска хоста или захвата. Запуск из корня проекта в Windows:
// zig cc tests/native/NvencHostTransfer/main.c -I third_party/nvenc -DUNICODE -D_UNICODE -luser32 -lshell32 -ld3d11 -ldxgi -o nvenc-host-check.exe
// .\nvenc-host-check.exe
#include "../../../src/native/Aura.Media/encoder_host.c"
#include <stdlib.h>

#define CHECK(ok) do { if (!(ok)) { fprintf(stderr, "line %d: %s\n", __LINE__, #ok); exit(1); } } while (0)

static HRESULT acquire_result, release_result;
static int acquired, copied, released, submitted;
static ID3D11Texture2D shared, input;

static HRESULT STDMETHODCALLTYPE acquire(IDXGIKeyedMutex* mutex, UINT64 key, DWORD timeout) {
    CHECK(mutex == g_sharedLock[0] && key == 1 && timeout == 200);
    acquired++;
    return acquire_result;
}

static void STDMETHODCALLTYPE copy_resource(ID3D11DeviceContext* context, ID3D11Resource* dst, ID3D11Resource* src) {
    CHECK(context == g_context && dst == (ID3D11Resource*)&input && src == (ID3D11Resource*)&shared);
    CHECK(acquired == 1 && acquire_result == S_OK && !released);
    copied++;
}

static HRESULT STDMETHODCALLTYPE release_key(IDXGIKeyedMutex* mutex, UINT64 key) {
    CHECK(mutex == g_sharedLock[0] && key == 0 && copied == 1);
    released++;
    return release_result;
}

static NVENCSTATUS NVENCAPI map_input(void* encoder, NV_ENC_MAP_INPUT_RESOURCE* map) {
    CHECK(encoder == g_session && map->registeredResource == &input);
    CHECK(released == 1 && release_result == S_OK);
    map->mappedResource = &input;
    map->mappedBufferFmt = NV_ENC_BUFFER_FORMAT_NV12;
    return NV_ENC_SUCCESS;
}

static NVENCSTATUS NVENCAPI encode(void* encoder, NV_ENC_PIC_PARAMS* pic) {
    CHECK(encoder == g_session && pic->inputBuffer == &input);
    return ++submitted == 1 ? NV_ENC_ERR_ENCODER_BUSY : NV_ENC_SUCCESS;
}

static NVENCSTATUS NVENCAPI unmap(void* encoder, NV_ENC_INPUT_PTR texture) {
    CHECK(encoder == g_session && texture == &input);
    return NV_ENC_SUCCESS;
}

static void rejected(HRESULT take, HRESULT give, int expected, int copies) {
    acquired = copied = released = 0;
    acquire_result = take;
    release_result = give;
    i64(OFF_OUT)[1] = 1; // подтверждение предыдущего кадра не должно пережить отказ
    CHECK(handle_encode() == expected);
    CHECK(i64(OFF_OUT)[0] == (take != S_OK ? take : give) && i64(OFF_OUT)[1] == 0);
    CHECK(acquired == 1 && copied == copies && released == copies);
    CHECK(submitted == 0 && !g_accepted);
}

int main(void) {
    static int64_t wire[64];
    static IDXGIKeyedMutexVtbl mutex_vtable = { .AcquireSync = acquire, .ReleaseSync = release_key };
    static IDXGIKeyedMutex mutex = { &mutex_vtable };
    static ID3D11DeviceContextVtbl context_vtable = { .CopyResource = copy_resource };
    static ID3D11DeviceContext context = { &context_vtable };
    Session session = {0};
    InitializeCriticalSection(&session.lock);
    InitializeCriticalSection(&session.apiLock);
    session.encoder = &session;
    session.api.nvEncMapInputResource = map_input;
    session.api.nvEncEncodePicture = encode;
    session.api.nvEncUnmapInputResource = unmap;
    session.slotCount = session.registeredCount = 1;
    session.registered[0].texture = session.registered[0].handle = &input;
    g_session = &session;
    g_view = (uint8_t*)wire;
    g_sharedLock[0] = &mutex;
    g_shared[0] = &shared;
    g_inputs[0] = &input;
    g_inputCount = g_slotCount = 1;
    g_context = &context;

    i64(OFF_ARGS)[0] = 1;
    CHECK(handle_encode() == ENCODE_BAD_SLOT && !acquired && !i64(OFF_OUT)[1]);
    i64(OFF_ARGS)[0] = 0;
    rejected(WAIT_TIMEOUT, S_OK, ENCODE_SLOT_TIMEOUT, 0);
    rejected(WAIT_ABANDONED, S_OK, ENCODE_SLOT_ABANDONED, 0);
    rejected(DXGI_ERROR_DEVICE_REMOVED, S_OK, ENCODE_ACQUIRE_FAILED, 0);
    rejected(S_FALSE, S_OK, ENCODE_ACQUIRE_FAILED, 0);
    rejected(S_OK, DXGI_ERROR_DEVICE_REMOVED, ENCODE_RELEASE_FAILED, 1);
    rejected(S_OK, S_FALSE, ENCODE_RELEASE_FAILED, 1);

    acquire_result = release_result = S_OK;
    acquired = copied = released = 0;
    CHECK(handle_encode() == -(int)NV_ENC_ERR_ENCODER_BUSY && i64(OFF_OUT)[1] == 1);
    CHECK(!i64(OFF_OUT)[0] && submitted == 1 && g_accepted == 0);
    i64(OFF_ARGS)[3] = 1;
    CHECK(handle_encode() == 1 && !i64(OFF_OUT)[1]); // повтор не возвращает ключ ещё раз
    CHECK(acquired == 1 && copied == 1 && released == 1 && submitted == 2 && g_accepted == 1);
    i64(OFF_ARGS)[3] = 0;
    CHECK(handle_encode() == ENCODE_NO_INPUT && acquired == 1 && !i64(OFF_OUT)[1]);
    DeleteCriticalSection(&session.lock);
    DeleteCriticalSection(&session.apiLock);
    puts("PASS: NVENC host handshake, timeout, abandonment, acquire/release failures, busy retry and no free input");
    return 0;
}
