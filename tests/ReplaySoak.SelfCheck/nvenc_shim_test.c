// Synthetic NVENC function table. No D3D device, NVIDIA DLL, capture or GPU.
#include "../../src/native/Aura.Media/nvenc_shim.c"
#include <stdlib.h>
#include "../../src/native/Aura.Media/rc_probe_policy.h"

#define CHECK(x) do { if (!(x)) { fprintf(stderr, "line %d: %s\n", __LINE__, #x); exit(1); } } while (0)
#define API static NVENCSTATUS NVENCAPI
static int attempt, fallback, released, registered;
static NVENCSTATUS mapStatus, pictureStatus, reconfigureStatus, unmapStatus;

API open_device(NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS* p, void** encoder) {
    CHECK(p->apiVersion == NVENCAPI_VERSION && p->deviceType == NV_ENC_DEVICE_TYPE_DIRECTX);
    *encoder = p->device;
    return NV_ENC_SUCCESS;
}
API caps(void* e, GUID codec, NV_ENC_CAPS_PARAM* p, int* value) {
    *value = p->capsToQuery == NV_ENC_CAPS_NUM_MAX_BFRAMES ? 2 :
             p->capsToQuery == NV_ENC_CAPS_SUPPORT_10BIT_ENCODE ? !fallback : 1;
    return NV_ENC_SUCCESS;
}
API preset(void* e, GUID codec, GUID id, NV_ENC_TUNING_INFO tuning, NV_ENC_PRESET_CONFIG* p) {
    CHECK(tuning == NV_ENC_TUNING_INFO_HIGH_QUALITY);
    CHECK(memcmp(&codec, &NV_ENC_CODEC_HEVC_GUID, sizeof(GUID)) == 0);
    CHECK(memcmp(&id, fallback ? &NV_ENC_PRESET_P5_GUID : &NV_ENC_PRESET_P4_GUID, sizeof(GUID)) == 0);
    return NV_ENC_SUCCESS;
}
API initialize(void* e, NV_ENC_INITIALIZE_PARAMS* p) {
    ++attempt;
    CHECK(p->enableEncodeAsync && p->enablePTD && p->frameRateNum == 60 && p->frameRateDen == 1);
    CHECK(p->encodeWidth == (fallback ? 1920 : 2560) && p->encodeHeight == (fallback ? 1080 : 1440));
    if (fallback && attempt == 1) {
        CHECK(p->encodeConfig->rcParams.enableLookahead && p->encodeConfig->rcParams.multiPass);
        return NV_ENC_ERR_UNSUPPORTED_PARAM;
    }
    return NV_ENC_SUCCESS;
}
API buffer(void* e, NV_ENC_CREATE_BITSTREAM_BUFFER* p) { p->bitstreamBuffer = e; return NV_ENC_SUCCESS; }
API event_op(void* e, NV_ENC_EVENT_PARAMS* p) { CHECK(p->completionEvent); return NV_ENC_SUCCESS; }
API destroy_buffer(void* e, NV_ENC_OUTPUT_PTR b) { return NV_ENC_SUCCESS; }
API destroy(void* e) { return NV_ENC_SUCCESS; }
API register_input(void* e, NV_ENC_REGISTER_RESOURCE* p) {
    ++registered;
    p->registeredResource = p->resourceToRegister;
    return NV_ENC_SUCCESS;
}
API unregister_input(void* e, NV_ENC_REGISTERED_PTR b) { return NV_ENC_SUCCESS; }
API map_input(void* e, NV_ENC_MAP_INPUT_RESOURCE* p) {
    p->mappedResource = p->registeredResource;
    return mapStatus;
}
API unmap(void* e, NV_ENC_INPUT_PTR b) { ++released; return unmapStatus; }
API lock_busy(void* e, NV_ENC_LOCK_BITSTREAM* p) { return NV_ENC_ERR_LOCK_BUSY; }
API picture(void* e, NV_ENC_PIC_PARAMS* p) { CHECK(p->inputTimeStamp == 123); return pictureStatus; }
API reconfigure(void* e, NV_ENC_RECONFIGURE_PARAMS* p) { return reconfigureStatus; }

static int fake_api(Session* s, char* err, int cap) {
    s->api.nvEncOpenEncodeSessionEx = open_device;
    s->api.nvEncGetEncodeCaps = caps;
    s->api.nvEncGetEncodePresetConfigEx = preset;
    s->api.nvEncInitializeEncoder = initialize;
    s->api.nvEncCreateBitstreamBuffer = buffer;
    s->api.nvEncRegisterAsyncEvent = s->api.nvEncUnregisterAsyncEvent = event_op;
    s->api.nvEncDestroyBitstreamBuffer = destroy_buffer;
    s->api.nvEncDestroyEncoder = destroy;
    s->api.nvEncRegisterResource = register_input;
    s->api.nvEncUnregisterResource = unregister_input;
    s->api.nvEncMapInputResource = map_input;
    s->api.nvEncUnmapInputResource = unmap;
    s->api.nvEncEncodePicture = picture;
    s->api.nvEncLockBitstream = lock_busy;
    s->api.nvEncReconfigureEncoder = reconfigure;
    return 1;
}

static void run(int quality, int retry) {
    fallback = retry;
    attempt = registered = released = 0;
    int32_t max = quality ? 60000000 : 30000000;
    AuraNvencConfig c = { 1, retry ? 1920 : 2560, retry ? 1080 : 1440, 60, 30000000, max, max,
        1, 120, retry ? 5 : 4, retry ? 16 : 0, retry ? 2 : 0, retry, 0, 8, retry, 8, quality, 25 * 256 + 105 };
    AuraNvencApplied a = {0};
    void* handle = NULL;
    char err[512] = {0};
    CHECK(create_with_api(&c, &c, &a, &handle, err, sizeof(err), fake_api));
    Session* s = handle;
    NV_ENC_RC_PARAMS* rc = &s->config.rcParams;
    CHECK(attempt == 1 + retry && a.bufferCount == 8 && a.tenBit == !retry && a.bFrames == 2 * retry);
    CHECK(s->config.frameIntervalP == 1 + a.bFrames && s->config.gopLength == 120);
    CHECK(memcmp(&s->config.profileGUID, retry ? &NV_ENC_HEVC_PROFILE_MAIN_GUID :
                                             &NV_ENC_HEVC_PROFILE_MAIN10_GUID, sizeof(GUID)) == 0);
    CHECK(rc->rateControlMode == (quality ? NV_ENC_PARAMS_RC_VBR : NV_ENC_PARAMS_RC_CBR));
    CHECK(rc->averageBitRate == (quality ? 0 : 30000000));
    CHECK(rc->maxBitRate == (uint32_t)max && rc->vbvBufferSize == (uint32_t)max);
    CHECK(!quality || (rc->targetQuality == 25 && rc->targetQualityLSB == 105));
    CHECK(a.multipass == 0 && a.lookahead == 0 && !a.temporalAq && a.spatialAq == retry);
    CHECK(!rc->enableLookahead && !rc->multiPass && !rc->enableTemporalAQ && rc->enableAQ == retry);
    reconfigureStatus = NV_ENC_ERR_UNSUPPORTED_PARAM;
    CHECK(aura_nvenc_reconfigure(s, 2, 1) == -NV_ENC_ERR_UNSUPPORTED_PARAM && !rc->multiPass);
    reconfigureStatus = NV_ENC_SUCCESS;
    CHECK(aura_nvenc_reconfigure(s, 1, 0) == 0 && rc->multiPass == NV_ENC_TWO_PASS_QUARTER_RESOLUTION);
    int64_t m, p;
    mapStatus = NV_ENC_ERR_MAP_FAILED;
    CHECK(aura_nvenc_encode_timed(s, &c, 123, 0, &m, &p) == -NV_ENC_ERR_MAP_FAILED);
    CHECK(m >= 0 && p == -1 && !s->sent && !released);
    mapStatus = NV_ENC_SUCCESS;
    pictureStatus = NV_ENC_ERR_ENCODER_BUSY;
    CHECK(aura_nvenc_encode_timed(s, &c, 123, 0, &m, &p) == -NV_ENC_ERR_ENCODER_BUSY);
    CHECK(m >= 0 && p >= 0 && !s->sent && released == 1);
    pictureStatus = NV_ENC_ERR_NEED_MORE_INPUT;
    CHECK(aura_nvenc_encode_timed(s, &c, 123, 0, &m, &p) == 2 && s->sent == 1);
    pictureStatus = NV_ENC_SUCCESS;
    CHECK(aura_nvenc_encode(s, &a, 123, 0) == 1 && s->sent == 2 && registered == 2);
    aura_nvenc_destroy(s);
    CHECK(released == 3);
}

static void probe_modes(void) {
    AuraNvencConfig c = { .codec = 1, .width = 2560, .height = 1440, .fps = 60, .bitrate = 30000000,
                          .gopLength = 120, .preset = 4, .tenBit = 1, .bufferCount = 8 };
    ProbeMode mode;
    CHECK(!probe_prepare("unknown", &c, &mode) && !probe_prepare("cq", &c, &mode));
    CHECK(!probe_prepare("cq0", &c, &mode) && !probe_prepare("cqp-1", &c, &mode));
    const char* names[] = {"cbr", "cbr2", "cq25.41", "cqp23", "vbr2", "vbr15", "vbrvbv1", "vbrreset"};
    for (int i = 0; i < 8; i++) {
        CHECK(probe_prepare(names[i], &c, &mode));
        AuraNvencApplied a = { 0 };
        void* handle = NULL;
        char error[512] = {0};
        fallback = attempt = 0;
        CHECK(create_with_api(&c, &c, &a, &handle, error, sizeof(error), fake_api));
        Session* s = handle;
        const NV_ENC_RC_PARAMS* rc = &s->config.rcParams;
        if (i >= 3) {
            reconfigureStatus = NV_ENC_ERR_UNSUPPORTED_PARAM;
            CHECK(probe_apply(s, &c, mode) == NV_ENC_ERR_UNSUPPORTED_PARAM);
            CHECK(rc->rateControlMode == NV_ENC_PARAMS_RC_CBR);
        }
        reconfigureStatus = NV_ENC_SUCCESS;
        CHECK(probe_apply(s, &c, mode) == NV_ENC_SUCCESS);
        CHECK(a.bufferCount == 8 && a.spatialAq == 0 && a.multipass == 0);
        if (i < 2) {
            CHECK(rc->rateControlMode == NV_ENC_PARAMS_RC_CBR && rc->averageBitRate == 30000000);
            CHECK(rc->vbvBufferSize == (i ? 60000000u : 30000000u));
        } else if (i == 2) {
            CHECK(rc->rateControlMode == NV_ENC_PARAMS_RC_VBR && rc->averageBitRate == 0);
            CHECK(rc->targetQuality == 25 && rc->targetQualityLSB == 105 && rc->maxBitRate == 60000000);
        } else if (i == 3) {
            CHECK(rc->rateControlMode == NV_ENC_PARAMS_RC_CONSTQP && rc->constQP.qpInterP == 23);
        } else {
            CHECK(rc->rateControlMode == NV_ENC_PARAMS_RC_VBR && rc->averageBitRate == 30000000);
            CHECK(!rc->targetQuality && !rc->targetQualityLSB);
            CHECK(rc->maxBitRate == (i == 5 ? 45000000u : 60000000u));
            CHECK(rc->vbvBufferSize == (i == 6 ? 30000000u : rc->maxBitRate));
        }
        aura_nvenc_destroy(s);
    }
    ProbeOutput stats = { .first = 10000000, .fps = 60, .frames = 1800 };
    CHECK(probe_packet(&stats, 10000000, 11, NV_ENC_PIC_TYPE_IDR));
    CHECK(probe_packet(&stats, 9999999, 20, NV_ENC_PIC_TYPE_I));
    CHECK(probe_packet(&stats, 210000000, 37, NV_ENC_PIC_TYPE_P));
    CHECK(probe_packet(&stats, 110000000, 31, NV_ENC_PIC_TYPE_B));
    CHECK(!probe_packet(&stats, 310000000, 42, NV_ENC_PIC_TYPE_I));
    CHECK(stats.warm == 1 && stats.warmBytes == 20 && stats.got == 3 && stats.bytes == 79 && stats.keys == 1);
    CHECK(stats.part[0] == 11 && stats.part[1] == 31 && stats.part[2] == 37);
    CHECK(stats.seg[0] == 11 && stats.seg[1] == 31 && stats.seg[2] == 37);
    puts("PASS rc_probe: eight RC variants, rejected reconfigurations, reordered packets and warmup boundary");
}

static void failed_unmap(void) {
    AuraNvencConfig c = { .codec = 1, .width = 2560, .height = 1440, .fps = 60, .bitrate = 30000000,
                          .gopLength = 120, .preset = 4, .tenBit = 1, .bufferCount = 8 };
    for (int path = 0; path < 3; path++) {
        AuraNvencApplied a = { 0 };
        void* handle = NULL;
        char error[512] = {0};
        fallback = attempt = registered = released = 0;
        mapStatus = NV_ENC_SUCCESS;
        unmapStatus = NV_ENC_ERR_RESOURCE_NOT_MAPPED;
        CHECK(create_with_api(&c, &c, &a, &handle, error, sizeof(error), fake_api));
        Session* s = handle;
        int64_t m, p;
        if (path == 0) {
            pictureStatus = NV_ENC_ERR_ENCODER_BUSY;
            CHECK(aura_nvenc_encode_timed(s, &c, 123, 0, &m, &p) == -1001);
            CHECK(m >= 0 && p >= 0 && !s->sent);
        } else if (path == 1) {
            // A retained mapping in the next slot. Stop before registering a new texture.
            s->slots[0].mapped = &a;
            CHECK(aura_nvenc_encode_timed(s, &c, 123, 0, &m, &p) == -1001);
            CHECK(!registered && m == -1 && p == -1);
        } else {
            pictureStatus = NV_ENC_SUCCESS;
            CHECK(aura_nvenc_encode(s, &c, 123, 0) == 1);
            CHECK(aura_nvenc_encode(s, &a, 123, 0) == 1);
            const uint8_t* data;
            int size, type;
            int64_t pts;
            CHECK(SetEvent(s->slots[0].event) && SetEvent(s->slots[1].event));
            CHECK(aura_nvenc_get(s, 0, &data, &size, &pts, &type) == -3 - NV_ENC_ERR_LOCK_BUSY);
            CHECK(aura_nvenc_get(s, 0, &data, &size, &pts, &type) == -3 - 1001);
        }
        CHECK(released == 1 && strstr(s->lastError, "nvEncUnmapInputResource"));
        unmapStatus = pictureStatus = NV_ENC_SUCCESS;
        CHECK(aura_nvenc_encode_timed(s, &c, 123, 0, &m, &p) == -1001);
        CHECK(m == -1 && p == -1 && released == 1);
        aura_nvenc_destroy(s);
        CHECK(released == (path == 2 ? 2 : 1));
    }
    puts("PASS failed unmap: busy, retained slot and skipped output cannot retry or map a new input");
}

int main(void) {
    failed_unmap();
    probe_modes();
    for (int q = 0; q <= 1; ++q) for (int r = 0; r <= 1; ++r) run(q, r);
    puts("PASS synthetic SDK table: HEVC P4/P5, CQ/CBR, retry, 8/10-bit, reconfigure, timed and legacy encode");
    return 0;
}
