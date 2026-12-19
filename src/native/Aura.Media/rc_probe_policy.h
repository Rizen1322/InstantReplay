// Политика только лабораторного rc_probe. Подключать после nvenc_shim.c.
// В приложении конфигурацию выбирают NvencSession.ConfigFor и RateControlPolicy.
typedef struct ProbeMode {
    int legacyVbr, constantQp;
} ProbeMode;

static int probe_prepare(const char* mode, AuraNvencConfig* c, ProbeMode* selected) {
    if (c->bitrate <= 0 || c->bitrate > INT32_MAX / 2) return 0;
    *selected = (ProbeMode){0, -1};
    c->rateMode = 0;
    c->maxBitrate = c->bitrate;
    c->vbvBuffer = c->bitrate;
    c->targetQuality = 0;
    if (!strcmp(mode, "cbr")) return 1;
    c->vbvBuffer = c->bitrate * 2;
    if (!strcmp(mode, "cbr2")) return 1;
    c->maxBitrate = c->bitrate * 2;
    if (!strcmp(mode, "vbr2") || !strcmp(mode, "vbr15") || !strcmp(mode, "vbrvbv1") || !strcmp(mode, "vbrreset")) {
        selected->legacyVbr = 1;
        if (!strcmp(mode, "vbr15")) c->maxBitrate = c->vbvBuffer = c->bitrate + c->bitrate / 2;
        if (!strcmp(mode, "vbrvbv1")) c->vbvBuffer = c->bitrate;
        return 1;
    }
    char* end;
    if (!strncmp(mode, "cqp", 3)) {
        long qp = strtol(mode + 3, &end, 10);
        if (end == mode + 3 || *end || qp < 0 || qp > 49) return 0;
        selected->constantQp = (int)qp;
        return 1;
    }
    if (!strncmp(mode, "cq", 2)) {
        double quality = strtod(mode + 2, &end);
        if (*end || !(quality >= 1 && quality <= 51)) return 0;
        c->rateMode = 1;
        c->targetQuality = (int)(quality * 256.0 + 0.5);
        return 1;
    }
    return 0;
}

// CQ и CBR открываются через штатную прослойку. Устаревший VBR со средним
// битрейтом и CQP требуют отдельной настройки. Отказ нельзя засчитать как успех.
static NVENCSTATUS probe_apply(Session* session, const AuraNvencConfig* c, ProbeMode mode) {
    if (!mode.legacyVbr && mode.constantQp < 0) return NV_ENC_SUCCESS;
    NV_ENC_CONFIG config = session->config;
    NV_ENC_RC_PARAMS* rc = &config.rcParams;
    rc->targetQuality = rc->targetQualityLSB = 0;
    if (mode.legacyVbr) {
        rc->rateControlMode = NV_ENC_PARAMS_RC_VBR;
        rc->averageBitRate = (uint32_t)c->bitrate;
        rc->maxBitRate = (uint32_t)c->maxBitrate;
        rc->vbvBufferSize = rc->vbvInitialDelay = (uint32_t)c->vbvBuffer;
    } else {
        int qp = mode.constantQp;
        rc->rateControlMode = NV_ENC_PARAMS_RC_CONSTQP;
        rc->constQP.qpIntra = (uint32_t)(qp > 2 ? qp - 2 : qp);
        rc->constQP.qpInterP = (uint32_t)qp;
        rc->constQP.qpInterB = (uint32_t)(qp + 2);
    }
    NV_ENC_RECONFIGURE_PARAMS p = { 0 };
    p.version = NV_ENC_RECONFIGURE_PARAMS_VER;
    p.reInitEncodeParams = session->init;
    p.reInitEncodeParams.encodeConfig = &config;
    p.resetEncoder = p.forceIDR = 1;
    NVENCSTATUS status = session->api.nvEncReconfigureEncoder(session->encoder, &p);
    if (status == NV_ENC_SUCCESS) {
        session->config = config;
        describe_rc(session);
    }
    return status;
}

typedef struct ProbeOutput {
    int64_t first, bytes, warmBytes, part[3], seg[64];
    int fps, frames, warm, got, keys;
} ProbeOutput;

// Учитываем PTS, а не порядок выдачи. Хвост разгона может прийти уже на движении.
static int probe_packet(ProbeOutput* stats, int64_t pts, int size, int type) {
    if (size <= 0 || pts < 0) return 0;
    if (pts < stats->first) {
        stats->warmBytes += size;
        stats->warm++;
        return 1;
    }
    if (pts - stats->first > (int64_t)stats->frames * 10000000 / stats->fps) return 0;
    int64_t frame = ((pts - stats->first) * stats->fps + 5000000) / 10000000;
    if (frame >= stats->frames) return 0;
    stats->bytes += size;
    stats->part[frame * 3 / stats->frames] += size;
    int64_t seg = frame / (stats->fps * 10);
    if (seg < 64) stats->seg[seg] += size;
    stats->got++;
    if (type == NV_ENC_PIC_TYPE_IDR || type == NV_ENC_PIC_TYPE_I) stats->keys++;
    return 1;
}
