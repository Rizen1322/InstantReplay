// Без NVIDIA и живого захвата. Запуск из корня проекта в Windows:
// zig cc tests/native/NvencInputLifecycle/main.c -I third_party/nvenc -o nvenc-input-check.exe
// .\nvenc-input-check.exe
#include "../../../src/native/Aura.Media/nvenc_shim.c"
#include <stdlib.h>

#define CHECK(ok) do { if (!(ok)) { fprintf(stderr, "line %d: %s\n", __LINE__, #ok); exit(1); } } while (0)
enum { COUNT = 8 };
enum Fault { OK, LOCK_BUSY, LOCK_FAIL, UNLOCK_FAIL, UNMAP_FAIL, SUBMIT_BUSY, SUBMIT_UNMAP_FAIL };
static enum Fault fault;
static int bframes, released;
static int inputs[COUNT];
static unsigned char encoded[] = { 0x7e };

static NVENCSTATUS NVENCAPI map_input(void* encoder, NV_ENC_MAP_INPUT_RESOURCE* map) {
    (void)encoder;
    map->mappedResource = map->registeredResource;
    map->mappedBufferFmt = NV_ENC_BUFFER_FORMAT_NV12;
    return NV_ENC_SUCCESS;
}

static NVENCSTATUS NVENCAPI encode(void* encoder, NV_ENC_PIC_PARAMS* pic) {
    Session* s = encoder;
    CHECK(pic->inputBuffer == &inputs[s->sent % COUNT]);
    if (fault == SUBMIT_BUSY || fault == SUBMIT_UNMAP_FAIL) return NV_ENC_ERR_ENCODER_BUSY;
    return (s->sent % 3 == 1) ? NV_ENC_ERR_NEED_MORE_INPUT : NV_ENC_SUCCESS;
}

static NVENCSTATUS NVENCAPI lock_output(void* encoder, NV_ENC_LOCK_BITSTREAM* output) {
    Session* s = encoder;
    CHECK(output->outputBitstream == &s->slots[s->got % COUNT]);
    if (fault == LOCK_BUSY) return NV_ENC_ERR_LOCK_BUSY;
    if (fault == LOCK_FAIL) return NV_ENC_ERR_INVALID_CALL;
    // Порядок картинок при двух B-кадрах: 0 3 1 2 6 4 5 ...
    int64_t n = s->got;
    int64_t pts = n == 0 ? 0 : (n - 1) % (bframes + 1) == 0 ? n + bframes : n - 1;
    output->outputTimeStamp = (uint64_t)pts;
    output->bitstreamBufferPtr = encoded;
    output->bitstreamSizeInBytes = sizeof encoded;
    return NV_ENC_SUCCESS;
}

static NVENCSTATUS NVENCAPI unlock_output(void* encoder, NV_ENC_OUTPUT_PTR output) {
    (void)encoder; (void)output;
    return fault == UNLOCK_FAIL ? NV_ENC_ERR_INVALID_CALL : NV_ENC_SUCCESS;
}

static NVENCSTATUS NVENCAPI fake_unmap(void* encoder, NV_ENC_INPUT_PTR input) {
    Session* s = encoder;
    CHECK(input == &inputs[s->got % COUNT]);
    if (fault == UNMAP_FAIL || fault == SUBMIT_UNMAP_FAIL) return NV_ENC_ERR_INVALID_CALL;
    released++;
    return NV_ENC_SUCCESS;
}

static void init(Session* s) {
    InitializeCriticalSection(&s->lock);
    InitializeCriticalSection(&s->apiLock);
    s->encoder = s;
    s->api.nvEncMapInputResource = map_input;
    s->api.nvEncEncodePicture = encode;
    s->api.nvEncLockBitstream = lock_output;
    s->api.nvEncUnlockBitstream = unlock_output;
    s->api.nvEncUnmapInputResource = fake_unmap;
    s->slotCount = s->registeredCount = COUNT;
    for (int i = 0; i < COUNT; i++) {
        s->registered[i].texture = s->registered[i].handle = &inputs[i];
        s->slots[i].bitstream = &s->slots[i];
        s->slots[i].event = CreateEventW(NULL, FALSE, FALSE, NULL);
        CHECK(s->slots[i].event != NULL);
    }
    released = 0;
    fault = OK;
}

static void finish(Session* s) {
    if (s->out) HeapFree(GetProcessHeap(), 0, s->out);
    for (int i = 0; i < COUNT; i++) CloseHandle(s->slots[i].event);
    DeleteCriticalSection(&s->lock);
    DeleteCriticalSection(&s->apiLock);
}

static int read_output(Session* s) {
    const uint8_t* data = NULL;
    int size = 0, type = 0;
    int64_t pts = -1;
    int result = aura_nvenc_get(s, 0, &data, &size, &pts, &type);
    if (result > 0) CHECK(size == 1 && data[0] == encoded[0]);
    return result;
}

static void full_ring(void) {
    Session s = {0};
    init(&s);
    for (int i = 0; i < COUNT; i++) CHECK(aura_nvenc_encode(&s, &inputs[i], i, 0) > 0);
    for (int i = 0; i < COUNT * 4; i++) {
        int n = i % COUNT;
        CHECK(aura_nvenc_free_slots(&s) == 0);
        CHECK(read_output(&s) == 0 && released == i);
        CHECK(SetEvent(s.slots[n].event));
        CHECK(read_output(&s) == 1 && released == i + 1);
        CHECK(aura_nvenc_free_slots(&s) == 1);
        for (int j = 0; j < COUNT; j++) CHECK((s.slots[j].mapped == NULL) == (j == n));
        CHECK(aura_nvenc_encode(&s, &inputs[n], COUNT + i, 0) > 0);
    }
    finish(&s);
}

static void check_failure(enum Fault injected) {
    Session s = {0};
    init(&s);
    fault = injected;
    if (injected == SUBMIT_BUSY || injected == SUBMIT_UNMAP_FAIL) {
        int result = aura_nvenc_encode(&s, &inputs[0], 0, 0);
        if (injected == SUBMIT_BUSY) {
            CHECK(result == -NV_ENC_ERR_ENCODER_BUSY && !s.slots[0].mapped && released == 1);
            fault = OK;
            CHECK(aura_nvenc_encode(&s, &inputs[0], 0, 0) == 1);
            finish(&s);
            return;
        }
        CHECK(result < 0 && result != -NV_ENC_ERR_ENCODER_BUSY);
    } else {
        CHECK(aura_nvenc_encode(&s, &inputs[0], 0, 0) == 1);
        CHECK(SetEvent(s.slots[0].event));
        int result = read_output(&s);
        if (injected == LOCK_BUSY) {
            CHECK(result == 0 && s.got == 0 && s.slots[0].mapped);
            fault = OK;
            CHECK(read_output(&s) == 1 && !s.slots[0].mapped && released == 1);
            finish(&s);
            return;
        }
        CHECK(injected == LOCK_FAIL ? result < -2 : result == 2);
    }
    CHECK(s.got == 0 && s.slots[0].mapped && released == 0);
    CHECK(aura_nvenc_free_slots(&s) == 0);
    CHECK(aura_nvenc_encode(&s, &inputs[1], 1, 0) < 0);
    finish(&s);
}

int main(void) {
    for (bframes = 0; bframes <= 2; bframes++) full_ring();
    for (int i = LOCK_BUSY; i <= SUBMIT_UNMAP_FAIL; i++) check_failure((enum Fault)i);
    puts("PASS: NVENC B=0/1/2, 96 FIFO releases, busy retries and lock/unlock/unmap failures");
    return 0;
}
