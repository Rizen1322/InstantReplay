// Стенд управления битрейтом: кодирует кадры прослойкой Aura (nvenc_shim.c) и
// печатает фактический средний битрейт, число кадров и ключевых. Сравнивается с
// ffmpeg hevc_nvenc на тех же кадрах. Не входит в поставку.
//
// rc_probe.exe ширина высота fps битрейт кадров десять_бит перенастройка [источник [разгон [режим [файл [кодек]]]]]
//   источник: noise — шум; stdin — сырые кадры (nv12 или p010le) из ffmpeg
//   перенастройка: 1 — на трети кадров снять AQ, на двух третях вернуть (как подстройка нагрузки)
//   разгон: количество статичных кадров до выборки. В выходном файле они остаются.
//   режим: vbr2, vbr15, vbrvbv1, vbrreset, cbr, cbr2, cq1..51 или cqp0..51

#define COBJMACROS
#define INITGUID
#include "nvenc_shim.c"
#include <stdlib.h>
#include <limits.h>
#include <errno.h>

static int number(const char* text, int minimum, int maximum, int* value) {
    if (!text || text[0] < '0' || text[0] > '9') return 0;
    char* end;
    errno = 0;
    long parsed = strtol(text, &end, 10);
    if (errno == ERANGE || *end != '\0' || parsed < minimum || parsed > maximum) return 0;
    *value = (int)parsed;
    return 1;
}

// Никакой смены CBR на VBR после инициализации. У каждого варианта сразу
// заданы режим, среднее, максимум и объём VBV, включая разгон рабочего стола.
static int probe_rate(AuraNvencConfig* cfg, const char* mode, int bitrate) {
    if (!mode || bitrate <= 0) return 0;
    int64_t peak = (int64_t)bitrate * 2;
    int64_t vbv = peak;
    cfg->bitrate = bitrate;
    cfg->targetQuality = 0;
    if (strcmp(mode, "vbr2") == 0 || strcmp(mode, "vbrreset") == 0) {
        cfg->rateMode = AURA_RATE_VBR;
    } else if (strcmp(mode, "vbr15") == 0) {
        cfg->rateMode = AURA_RATE_VBR;
        peak = vbv = (int64_t)bitrate * 3 / 2;
    } else if (strcmp(mode, "vbrvbv1") == 0) {
        cfg->rateMode = AURA_RATE_VBR;
        vbv = bitrate;
    } else if (strcmp(mode, "cbr") == 0 || strcmp(mode, "cbr2") == 0) {
        cfg->rateMode = AURA_RATE_CBR;
        peak = bitrate;
        if (strcmp(mode, "cbr") == 0) vbv = bitrate;
    } else {
        int quality;
        if (strncmp(mode, "cqp", 3) == 0 && number(mode + 3, 0, 51, &quality)) {
            cfg->rateMode = AURA_RATE_CONSTQP;
            peak = vbv = 0;
        } else if (strncmp(mode, "cq", 2) == 0 && number(mode + 2, 1, 51, &quality)) {
            cfg->rateMode = AURA_RATE_CQ;
        } else return 0;
        cfg->targetQuality = quality * 256;
    }
    if (peak > INT32_MAX || vbv > INT32_MAX) return 0;
    cfg->maxBitrate = (int32_t)peak;
    cfg->vbvBuffer = (int32_t)vbv;
    return 1;
}

// SDK не предлагает обратного чтения работающего RC. Сверяем принятый
// драйвером NV_ENC_CONFIG, независимо от функции заполнения в прослойке.
static int matches_rate(const AuraNvencConfig* cfg, const NV_ENC_RC_PARAMS* rc) {
    int cq = cfg->rateMode == AURA_RATE_CQ;
    int qp = cfg->rateMode == AURA_RATE_CONSTQP;
    NV_ENC_PARAMS_RC_MODE mode = qp ? NV_ENC_PARAMS_RC_CONSTQP :
        (cfg->rateMode == AURA_RATE_CBR ? NV_ENC_PARAMS_RC_CBR : NV_ENC_PARAMS_RC_VBR);
    if (rc->rateControlMode != mode || rc->averageBitRate != (cq || qp ? 0u : (uint32_t)cfg->bitrate) ||
        rc->maxBitRate != (uint32_t)cfg->maxBitrate || rc->vbvBufferSize != (uint32_t)cfg->vbvBuffer ||
        rc->vbvInitialDelay != (uint32_t)cfg->vbvBuffer ||
        rc->targetQuality * 256 + rc->targetQualityLSB != (cq ? cfg->targetQuality : 0)) return 0;
    if (!qp) return 1;
    uint32_t quality = (uint32_t)cfg->targetQuality / 256u;
    return rc->constQP.qpInterP == quality && rc->constQP.qpIntra == (quality > 2 ? quality - 2 : quality) &&
           rc->constQP.qpInterB == (quality < 50 ? quality + 2 : 51);
}

static int reset_rate(Session* s, const AuraNvencConfig* cfg) {
    NV_ENC_CONFIG config = s->config;
    NV_ENC_RECONFIGURE_PARAMS p = { 0 };
    p.version = NV_ENC_RECONFIGURE_PARAMS_VER;
    p.reInitEncodeParams = s->init;
    p.reInitEncodeParams.encodeConfig = &config;
    p.resetEncoder = p.forceIDR = 1;
    NVENCSTATUS status = s->api.nvEncReconfigureEncoder(s->encoder, &p);
    if (status != NV_ENC_SUCCESS || !matches_rate(cfg, &config.rcParams)) return 0;
    s->config = config;
    return 1;
}

static int change_aq(Session* s, const AuraNvencConfig* cfg, int enable) {
    return aura_nvenc_reconfigure(s, 0, enable) == 0 &&
           s->config.rcParams.enableAQ == (uint32_t)enable &&
           s->config.rcParams.multiPass == NV_ENC_MULTI_PASS_DISABLED &&
           matches_rate(cfg, &s->config.rcParams);
}

typedef struct ProbeStats {
    int frames, warmup, fps;
    int received, warmFrames, keys;
    int64_t warmBytes, bytes, part[3], seg[64];
    int partFrames[3], segFrames[64];
} ProbeStats;

static int64_t timestamp(int frame, int fps) {
    return 123456789LL + (int64_t)frame * 10000000LL / fps;
}

static int count_frame(ProbeStats* stats, int64_t pts, int size, int type) {
    if (size <= 0 || pts < timestamp(0, stats->fps) ||
        pts > timestamp(stats->frames + stats->warmup - 1, stats->fps)) return 0;

    // Учитываем время самого кадра, в том числе при B-кадрах. timestamp
    // округляет вниз, поэтому обратное преобразование округляем вверх.
    int frame = (int)(((pts - timestamp(0, stats->fps)) * stats->fps + 9999999LL) / 10000000LL);
    if (pts != timestamp(frame, stats->fps)) return 0;
    frame -= stats->warmup;
    if (frame < 0) {
        stats->warmFrames++;
        stats->warmBytes += size;
        return 1;
    }
    int part = (int)((int64_t)frame * 3 / stats->frames);
    int segment = frame / (stats->fps * 10);
    if (segment > 63) segment = 63;
    stats->part[part] += size;
    stats->partFrames[part]++;
    stats->seg[segment] += size;
    stats->segFrames[segment]++;
    stats->bytes += size;
    stats->received++;
    if (type == NV_ENC_PIC_TYPE_IDR || type == NV_ENC_PIC_TYPE_I) stats->keys++;
    return 1;
}

#ifndef AURA_RATE_PROBE_TEST
#include <d3d11.h>
#include <dxgi1_2.h>
#include <io.h>
#include <fcntl.h>

static int receive_frame(Session* s, ProbeStats* stats, FILE* out) {
    const uint8_t* data;
    int size, type;
    int64_t pts;
    int status = aura_nvenc_get(s, 2000, &data, &size, &pts, &type);
    if (status != 1 || !data || !count_frame(stats, pts, size, type)) return 0;
    return !out || fwrite(data, 1, (size_t)size, out) == (size_t)size;
}

static int read_all(uint8_t* buf, size_t n) {
    size_t done = 0;
    while (done < n) {
        size_t r = fread(buf + done, 1, n - done, stdin);
        if (r == 0) return 0;
        done += r;
    }
    return 1;
}

static double mbps(int64_t bytes, int frames, int fps) {
    return frames > 0 ? bytes * 8.0 * fps / frames / 1e6 : 0;
}

static void report(const ProbeStats* p) {
    if (p->warmup > 0)
        printf("разгон: %d статичных кадров, %.2f Мбит/с\n", p->warmup, mbps(p->warmBytes, p->warmFrames, p->fps));
    printf("подано %d, получено %d, ключевых %d; средний %.1f Мбит/с; по третям %.1f / %.1f / %.1f\n",
           p->frames, p->received, p->keys, mbps(p->bytes, p->received, p->fps),
           mbps(p->part[0], p->partFrames[0], p->fps), mbps(p->part[1], p->partFrames[1], p->fps),
           mbps(p->part[2], p->partFrames[2], p->fps));
    printf("по 10 с (последняя группа включает остаток):");
    for (int i = 0; i < 64 && p->segFrames[i] > 0; i++) printf(" %.1f", mbps(p->seg[i], p->segFrames[i], p->fps));
    printf("\n");
}

int main(int argc, char** argv) {
    AuraNvencConfig cfg = { 0 };
    ProbeStats stats = { 0 };
    int bitrate, reconf;
    cfg.codec = 1;
    cfg.preset = 4;
    cfg.spatialAq = 1;
    cfg.aqStrength = 8;
    const char* mode = argc > 10 ? argv[10] : "vbr2";
    const char* bframes = getenv("PROBE_BFRAMES");
    const char* multipass = getenv("PROBE_MULTIPASS");
    int fromStdin = argc > 8 && strcmp(argv[8], "stdin") == 0;
    if (argc < 8 || argc > 13 ||
        !number(argv[1], 2, D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION, &cfg.width) || cfg.width % 2 ||
        !number(argv[2], 2, D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION, &cfg.height) || cfg.height % 2 ||
        !number(argv[3], 1, 10000000, &cfg.fps) || !number(argv[4], 1, INT32_MAX, &bitrate) ||
        !number(argv[5], 1, INT_MAX, &stats.frames) || !number(argv[6], 0, 1, &cfg.tenBit) ||
        !number(argv[7], 0, 1, &reconf) || (argc > 8 && !fromStdin && strcmp(argv[8], "noise") != 0) ||
        (argc > 9 && !number(argv[9], 0, INT_MAX - stats.frames, &stats.warmup)) ||
        (argc > 12 && !number(argv[12], 0, 2, &cfg.codec)) ||
        (bframes && !number(bframes, 0, 4, &cfg.bFrames)) ||
        (multipass && !number(multipass, 0, 2, &cfg.multipass)) ||
        !probe_rate(&cfg, mode, bitrate)) {
        fprintf(stderr, "rc_probe width height fps bps frames tenBit reconfigure [noise|stdin [warmup "
                        "[vbr2|vbr15|vbrvbv1|vbrreset|cbr|cbr2|cq1..51|cqp0..51 [output [codec]]]]]\n");
        return 2;
    }
    cfg.gopLength = cfg.fps * 2;
    stats.fps = cfg.fps;
    if (fromStdin && _setmode(_fileno(stdin), _O_BINARY) < 0) return 1;

    int success = 0;
    ID3D11Device* dev = NULL;
    ID3D11DeviceContext* ctx = NULL;
    ID3D11Texture2D* textures[MAX_BUFFERS] = { 0 };
    uint8_t* buf = NULL;
    void* session = NULL;
    FILE* out = NULL;
    D3D_FEATURE_LEVEL lv[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    AuraNvencApplied applied;
    char error[512] = { 0 };
    if (FAILED(D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, lv, 2, D3D11_SDK_VERSION, &dev, NULL, &ctx)))
        goto failed;
    if (!aura_nvenc_create(dev, &cfg, &applied, &session, error, sizeof error)) goto failed;
    Session* s = (Session*)session;
    if (!matches_rate(&cfg, &s->config.rcParams) || applied.tenBit != cfg.tenBit ||
        applied.bFrames != cfg.bFrames || applied.multipass != cfg.multipass ||
        applied.bufferCount < 1 || applied.bufferCount > MAX_BUFFERS) {
        fprintf(stderr, "Параметры не совпали с режимом %s. %s\n", mode, s->rcInfo);
        goto failed;
    }
    printf("%s: %s\n", mode, s->rcInfo);

    D3D11_TEXTURE2D_DESC d = { 0 };
    d.Width = cfg.width;
    d.Height = cfg.height;
    d.MipLevels = d.ArraySize = d.SampleDesc.Count = 1;
    d.Format = applied.tenBit ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
    d.Usage = D3D11_USAGE_DEFAULT;
    d.BindFlags = D3D11_BIND_RENDER_TARGET;
    for (int i = 0; i < applied.bufferCount; i++)
        if (FAILED(ID3D11Device_CreateTexture2D(dev, &d, NULL, &textures[i]))) goto failed;
    UINT pitch = (UINT)cfg.width * (applied.tenBit ? 2 : 1);
    size_t total = (size_t)pitch * cfg.height * 3 / 2;
    buf = (uint8_t*)malloc(total);
    if (!buf) goto failed;
    if (argc > 11 && !(out = fopen(argv[11], "wb"))) goto failed;

    uint32_t seed = 12345;
    memset(buf, 0x80, total);
    int count = stats.frames + stats.warmup;
    for (int i = 0; i < count; i++) {
        int f = i - stats.warmup;
        if (f >= 0) {
            if (fromStdin) {
                if (!read_all(buf, total)) goto failed;
            } else {
                for (size_t j = 0; j < total; j++) {
                    seed = seed * 1664525u + 1013904223u;
                    buf[j] = (uint8_t)(64 + ((seed >> 24) & 127));
                }
            }
            if (strcmp(mode, "vbrreset") == 0 && f > 0 && f % cfg.gopLength == 0 && !reset_rate(s, &cfg)) goto failed;
            if (reconf && f == stats.frames / 3 && !change_aq(s, &cfg, 0)) goto failed;
            if (reconf && f == (int64_t)stats.frames * 2 / 3 && !change_aq(s, &cfg, 1)) goto failed;
        }
        // Текстура соответствует слоту до его unmap, включая статичный разгон.
        ID3D11Texture2D* texture = textures[i % applied.bufferCount];
        ID3D11DeviceContext_UpdateSubresource(ctx, (ID3D11Resource*)texture, 0, NULL, buf, pitch, 0);
        if (aura_nvenc_encode(s, texture, timestamp(i, cfg.fps), 0) <= 0) goto failed;
        if (aura_nvenc_free_slots(s) <= 0 && !receive_frame(s, &stats, out)) goto failed;
    }
    aura_nvenc_end(s);
    while (stats.received + stats.warmFrames < count)
        if (!receive_frame(s, &stats, out)) goto failed;
    success = stats.received == stats.frames && stats.warmFrames == stats.warmup && matches_rate(&cfg, &s->config.rcParams);

failed:
    if (out && fclose(out) != 0) success = 0;
    aura_nvenc_destroy(session);
    free(buf);
    for (int i = 0; i < MAX_BUFFERS; i++)
        if (textures[i]) ID3D11Texture2D_Release(textures[i]);
    if (ctx) ID3D11DeviceContext_Release(ctx);
    if (dev) ID3D11Device_Release(dev);
    if (!success) {
        fprintf(stderr, "Прогон %s не состоялся. Получено %d из %d кадров. %s\n", mode, stats.received, stats.frames, error);
        return 1;
    }
    report(&stats);
    return 0;
}
#endif
