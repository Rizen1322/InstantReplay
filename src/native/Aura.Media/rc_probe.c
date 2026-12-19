// Лабораторный стенд NVENC. Нет захвата, пейсера и очередей Aura, в поставку не входит.
// rc_probe.exe width height fps bitrate frames tenBit toggleAQ [noise|stdin] [warmupFrames]
//              [vbr2|vbr15|vbrvbv1|vbrreset|cbr|cbr2|cqN|cqpN] [newOutput|-] [codec]
// Вход stdin — NV12/P010. В выходном потоке есть разгон для декодирования с первого IDR.
// Для проверки параметров приложения используется --dev --selftest-encode-file.

#define COBJMACROS
#define INITGUID
#include "nvenc_shim.c"
#include <d3d11.h>
#include <dxgi1_2.h>
#include <stdlib.h>
#include <io.h>
#include <fcntl.h>
#include "rc_probe_policy.h"

static int read_all(uint8_t* buf, size_t n) {
    size_t done = 0;
    while (done < n) {
        size_t r = fread(buf + done, 1, n - done, stdin);
        if (r == 0) return 0;
        done += r;
    }
    return 1;
}

static int receive(Session* session, FILE* out, ProbeOutput* stats) {
    const uint8_t* data = NULL;
    int size, type;
    int64_t pts;
    int g = aura_nvenc_get(session, 2000, &data, &size, &pts, &type);
    if (g != 1 || !probe_packet(stats, pts, size, type)) {
        fprintf(stderr, "get: %d, incomplete output\n", g);
        return 0;
    }
    if (out && fwrite(data, 1, (size_t)size, out) != (size_t)size) return 0;
    return 1;
}

int main(int argc, char** argv) {
    if (argc < 8 || argc > 13) return 1;
    int w = atoi(argv[1]), h = atoi(argv[2]), fps = atoi(argv[3]), bitrate = atoi(argv[4]);
    int frames = atoi(argv[5]), tenBit = atoi(argv[6]), reconf = atoi(argv[7]);
    int fromStdin = argc > 8 && !strcmp(argv[8], "stdin");
    int warmup = argc > 9 ? atoi(argv[9]) : 0;
    const char* mode = argc > 10 ? argv[10] : "vbr2";
    if (w < 2 || w > 16384 || w % 2 || h < 2 || h > 16384 || h % 2 || fps < 1 || fps > 1000 ||
        frames < 1 || warmup < 0 || warmup > INT32_MAX - frames || (tenBit != 0 && tenBit != 1) ||
        (argc > 8 && !fromStdin && strcmp(argv[8], "noise"))) return 1;
    if (fromStdin) _setmode(_fileno(stdin), _O_BINARY);

    // Фиксированный P4. Не моделирует выбор P5 или регулировку нагрузки в Aura.
    AuraNvencConfig cfg = { 0 };
    cfg.codec = argc > 12 ? atoi(argv[12]) : 1;
    cfg.width = w; cfg.height = h; cfg.fps = fps; cfg.bitrate = bitrate;
    cfg.tenBit = tenBit; cfg.gopLength = fps * 2; cfg.preset = 4;
    cfg.spatialAq = reconf ? 1 : 0; cfg.aqStrength = 8; cfg.bufferCount = 8;
    if (getenv("PROBE_BFRAMES")) cfg.bFrames = atoi(getenv("PROBE_BFRAMES"));
    if (getenv("PROBE_MULTIPASS")) cfg.multipass = atoi(getenv("PROBE_MULTIPASS"));
    ProbeMode selected;
    if (cfg.codec < 0 || cfg.codec > 2 || cfg.bFrames < 0 || cfg.bFrames > 4 ||
        cfg.multipass < 0 || cfg.multipass > 2 || !probe_prepare(mode, &cfg, &selected)) return 1;

    ID3D11Device* dev = NULL;
    ID3D11DeviceContext* ctx = NULL;
    ID3D11Texture2D* tex[8] = { 0 };
    void* s = NULL;
    FILE* out = NULL;
    uint8_t* buf = NULL;
    int result = 1;
    D3D_FEATURE_LEVEL lv[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    if (FAILED(D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, lv, 2, D3D11_SDK_VERSION, &dev, NULL, &ctx))) goto done;
    AuraNvencApplied applied; char err[512];
    if (!aura_nvenc_create(dev, &cfg, &applied, &s, err, sizeof err)) { fprintf(stderr, "create: %s\n", err); goto done; }
    if (applied.tenBit != tenBit || applied.bufferCount != 8 || applied.bFrames != cfg.bFrames ||
        applied.multipass != cfg.multipass || applied.spatialAq != cfg.spatialAq) {
        fprintf(stderr, "Requested profile not available\n");
        goto done;
    }
    NVENCSTATUS st = probe_apply((Session*)s, &cfg, selected);
    if (st != NV_ENC_SUCCESS) { fprintf(stderr, "mode %s rejected: %d\n", mode, (int)st); goto done; }
    char info[600];
    aura_nvenc_rc_info(s, info, sizeof info);
    printf("probe P4, %s, %s\n", mode, info);
    if (argc > 11 && strcmp(argv[11], "-") && !(out = fopen(argv[11], "wbx"))) goto done;

    D3D11_TEXTURE2D_DESC d = { 0 };
    d.Width = w; d.Height = h; d.MipLevels = 1; d.ArraySize = 1;
    d.Format = applied.tenBit ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
    d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = D3D11_BIND_RENDER_TARGET;
    for (int i = 0; i < 8; i++)
        if (FAILED(ID3D11Device_CreateTexture2D(dev, &d, NULL, &tex[i]))) goto done;
    int bpp = applied.tenBit ? 2 : 1;
    size_t total = (size_t)w * h * bpp * 3 / 2;
    buf = (uint8_t*)malloc(total);
    if (!buf) goto done;
    memset(buf, 0x80, total);
    if (tenBit) for (size_t i = 0; i < total; i += 2) buf[i] = 0;
    uint32_t seed = 12345;
    int64_t start = 123456789LL;
    ProbeOutput stats = { .first = start + (int64_t)warmup * 10000000 / fps, .fps = fps, .frames = frames };
    for (int index = 0; index < warmup + frames; index++) {
        int f = index - warmup;
        if (f >= 0) {
            if (fromStdin) {
                if (!read_all(buf, total)) { fprintf(stderr, "short input at %d/%d\n", f, frames); goto done; }
            } else {
                for (size_t i = 0; i < total; i++) {
                    seed = seed * 1664525u + 1013904223u;
                    buf[i] = (uint8_t)(64 + ((seed >> 24) & 127));
                    if (tenBit && i % 2 == 0) buf[i] &= 0xc0;
                }
            }
            if (!strcmp(mode, "vbrreset") && f > 0 && f % (fps * 2) == 0 &&
                probe_apply((Session*)s, &cfg, selected) != NV_ENC_SUCCESS) goto done;
            if (reconf && (f == frames / 3 || f == 2LL * frames / 3) &&
                aura_nvenc_reconfigure(s, cfg.multipass, f != frames / 3) != 0) goto done;
        }
        ID3D11Texture2D* t = tex[index % 8];
        ID3D11DeviceContext_UpdateSubresource(ctx, (ID3D11Resource*)t, 0, NULL, buf, (UINT)(w * bpp), 0);
        int64_t pts = start + (int64_t)index * 10000000 / fps;
        int r = aura_nvenc_encode(s, t, pts, 0);
        if (r <= 0) { fprintf(stderr, "encode %d: %d\n", index, r); goto done; }
        while (aura_nvenc_free_slots(s) <= 0) if (!receive(s, out, &stats)) goto done;
    }
    aura_nvenc_end(s);
    while (aura_nvenc_free_slots(s) < applied.bufferCount) if (!receive(s, out, &stats)) goto done;
    if (stats.warm != warmup || stats.got != frames || stats.bytes <= 0) goto done;
    if (out) {
        int closed = fclose(out);
        out = NULL;
        if (closed) goto done;
    }
    if (warmup) printf("разгон: %d кадров, %.2f Мбит/с\n", warmup, stats.warmBytes * 8.0 * fps / warmup / 1e6);
    printf("подано %d, получено %d, IDR/I %d, средний %.1f Мбит/с\n",
           frames, stats.got, stats.keys, stats.bytes * 8.0 * fps / stats.got / 1e6);
    printf("по третям:");
    for (int i = 0; i < 3; i++) {
        int64_t n = ((int64_t)frames * (i+1) + 2) / 3 - ((int64_t)frames * i + 2) / 3;
        if (n > 0) printf(" %.1f", stats.part[i] * 8.0 * fps / n / 1e6);
    }
    printf("\nпо 10 с:");
    for (int i = 0; i < 64 && i * fps * 10 < stats.got; i++) {
        int remaining = stats.got - i * fps * 10;
        int n = remaining < fps * 10 ? remaining : fps * 10;
        printf(" %.1f", stats.seg[i] * 8.0 * fps / n / 1e6);
    }
    printf("\n");
    result = 0;

done:
    if (out) fclose(out);
    if (s) aura_nvenc_destroy(s);
    for (int i = 0; i < 8; i++) if (tex[i]) ID3D11Texture2D_Release(tex[i]);
    free(buf);
    if (ctx) ID3D11DeviceContext_Release(ctx);
    if (dev) ID3D11Device_Release(dev);
    return result;
}
