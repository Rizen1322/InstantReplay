// zig cc tests/native/NvencRateAndTrace/main.c -I third_party/nvenc -o rc-test.exe
// Здесь нет D3D, загрузки драйвера и кодирования. Проверяем тот же код, что в стенде.
#define AURA_RATE_PROBE_TEST
#include "../../../src/native/Aura.Media/rc_probe.c"

#define CHECK(ok) do { if (!(ok)) { fprintf(stderr, "line %d: %s\n", __LINE__, #ok); exit(1); } } while (0)

static void check_modes(void) {
    const struct {
        const char* mode;
        NV_ENC_PARAMS_RC_MODE rate;
        unsigned average, max, vbv, cq;
    } cases[] = {
        { "vbr2", NV_ENC_PARAMS_RC_VBR, 1001, 2002, 2002, 0 },
        { "vbr15", NV_ENC_PARAMS_RC_VBR, 1001, 1501, 1501, 0 },
        { "vbrvbv1", NV_ENC_PARAMS_RC_VBR, 1001, 2002, 1001, 0 },
        { "vbrreset", NV_ENC_PARAMS_RC_VBR, 1001, 2002, 2002, 0 },
        { "cbr", NV_ENC_PARAMS_RC_CBR, 1001, 1001, 1001, 0 },
        { "cbr2", NV_ENC_PARAMS_RC_CBR, 1001, 1001, 2002, 0 },
        { "cq25", NV_ENC_PARAMS_RC_VBR, 0, 2002, 2002, 25 },
        { "cqp24", NV_ENC_PARAMS_RC_CONSTQP, 0, 0, 0, 0 },
        { "cqp51", NV_ENC_PARAMS_RC_CONSTQP, 0, 0, 0, 0 }
    };
    AuraNvencConfig cfg = { 0 };
    for (unsigned i = 0; i < sizeof cases / sizeof *cases; i++) {
        NV_ENC_RC_PARAMS rc = { 0 };
        rc.targetQuality = 33;
        rc.targetQualityLSB = 20;
        CHECK(probe_rate(&cfg, cases[i].mode, 1001));
        configure_rate(&rc, &cfg);
        CHECK(matches_rate(&cfg, &rc));
        CHECK(rc.rateControlMode == cases[i].rate && rc.averageBitRate == cases[i].average);
        CHECK(rc.maxBitRate == cases[i].max && rc.vbvBufferSize == cases[i].vbv && rc.vbvInitialDelay == cases[i].vbv);
        CHECK(rc.targetQuality == cases[i].cq && rc.targetQualityLSB == 0);
        if (strcmp(cases[i].mode, "cqp24") == 0)
            CHECK(rc.constQP.qpIntra == 22 && rc.constQP.qpInterP == 24 && rc.constQP.qpInterB == 26);
        if (strcmp(cases[i].mode, "cqp51") == 0) CHECK(rc.constQP.qpInterB == 51);
        rc.maxBitRate++;
        CHECK(!matches_rate(&cfg, &rc));
        rc.maxBitRate--;
        rc.rateControlMode = rc.rateControlMode == NV_ENC_PARAMS_RC_VBR ? NV_ENC_PARAMS_RC_CBR : NV_ENC_PARAMS_RC_VBR;
        CHECK(!matches_rate(&cfg, &rc));
    }
    CHECK(!probe_rate(&cfg, "vbr2", INT32_MAX));
    CHECK(!probe_rate(&cfg, "bad", 10));
    CHECK(!probe_rate(&cfg, "cq25x", 10));
    CHECK(!probe_rate(&cfg, "cqp52", 10));
    CHECK(!probe_rate(&cfg, "cq", 10));
    CHECK(!probe_rate(&cfg, "cbr", 0));
    CHECK(probe_rate(&cfg, "cq25", 1000000));
    cfg.targetQuality += 128;
    NV_ENC_RC_PARAMS rc = { 0 };
    configure_rate(&rc, &cfg);
    CHECK(rc.targetQuality == 25 && rc.targetQualityLSB == 128 && matches_rate(&cfg, &rc));
}

enum Fault { OK, REFUSAL, CHANGED } fault;

static NVENCSTATUS NVENCAPI reconfigure(void* encoder, NV_ENC_RECONFIGURE_PARAMS* params) {
    (void)encoder;
    if (fault == REFUSAL) return NV_ENC_ERR_INVALID_PARAM;
    if (fault == CHANGED) params->reInitEncodeParams.encodeConfig->rcParams.rateControlMode = NV_ENC_PARAMS_RC_CBR;
    return NV_ENC_SUCCESS;
}

static void check_reconfiguration(void) {
    Session s = { 0 };
    AuraNvencConfig cfg = { 0 };
    InitializeCriticalSection(&s.apiLock);
    s.encoder = &s;
    s.api.nvEncReconfigureEncoder = reconfigure;
    s.init.encodeConfig = &s.config;
    CHECK(probe_rate(&cfg, "vbrreset", 1000000));
    configure_rate(&s.config.rcParams, &cfg);
    fault = REFUSAL;
    CHECK(!reset_rate(&s, &cfg));
    CHECK(!change_aq(&s, &cfg, 1));
    CHECK(matches_rate(&cfg, &s.config.rcParams) && !s.config.rcParams.enableAQ);
    fault = OK;
    CHECK(reset_rate(&s, &cfg));
    CHECK(change_aq(&s, &cfg, 1));
    CHECK(change_aq(&s, &cfg, 0));
    fault = CHANGED;
    CHECK(!reset_rate(&s, &cfg));
    CHECK(!change_aq(&s, &cfg, 1));
    DeleteCriticalSection(&s.apiLock);
}

static void check_warmup(void) {
    ProbeStats stats = { .frames = 3, .warmup = 2, .fps = 60 };
    CHECK(count_frame(&stats, timestamp(0, 60), 10, NV_ENC_PIC_TYPE_IDR));
    CHECK(count_frame(&stats, timestamp(2, 60), 20, NV_ENC_PIC_TYPE_I));
    CHECK(count_frame(&stats, timestamp(1, 60), 10, NV_ENC_PIC_TYPE_B));
    CHECK(count_frame(&stats, timestamp(4, 60), 40, NV_ENC_PIC_TYPE_P));
    CHECK(count_frame(&stats, timestamp(3, 60), 30, NV_ENC_PIC_TYPE_B));
    CHECK(!count_frame(&stats, timestamp(5, 60), 50, NV_ENC_PIC_TYPE_I));
    CHECK(!count_frame(&stats, timestamp(3, 60) + 1, 50, NV_ENC_PIC_TYPE_I));
    CHECK(stats.warmFrames == 2 && stats.warmBytes == 20 && stats.received == 3 && stats.bytes == 90 && stats.keys == 1);
    CHECK(stats.part[0] == 20 && stats.part[1] == 30 && stats.part[2] == 40);
}

static void check_trace(uint64_t start) {
    Session s = { 0 };
    InitializeSRWLock(&s.traceLock);
    s.traceNext = start;
    TraceEntry entries[TRACE_TAIL];
    CHECK(trace_tail(&s, entries) == 0);

    // Последний вызов длится ещё один оборот кольца, пока соседний поток пишет.
    uint64_t late = trace_begin(&s, API_LOCK, 1000);
    CHECK(trace_tail(&s, entries) == 1 && entries[0].position == start && entries[0].exit == 0);
    for (unsigned i = 1; i <= TRACE_SIZE; i++) {
        uint64_t token = trace_begin(&s, API_ENCODE, 1000 + i);
        CHECK(token == start + i);
        trace_end(&s, token, NV_ENC_SUCCESS);
    }
    trace_end(&s, late, NV_ENC_ERR_INVALID_PARAM);
    CHECK(s.traceCount == TRACE_SIZE);
    CHECK(trace_tail(&s, entries) == TRACE_TAIL);
    char text[8192];
    int written = aura_nvenc_trace(&s, text, sizeof text);
    CHECK(written > 0 && written < (int)sizeof text);
    char* cursor = text;
    for (unsigned i = 0; i < TRACE_TAIL; i++) {
        unsigned n = (TRACE_SIZE + 1 - TRACE_TAIL) + i;
        CHECK(entries[i].frame == 1000 + n && entries[i].position == start + n);
        CHECK(entries[i].api == API_ENCODE && entries[i].status == NV_ENC_SUCCESS);
        CHECK(entries[i].exit >= entries[i].enter && entries[i].enter != 0);
        char frame[48];
        snprintf(frame, sizeof frame, "кадр %u ", 1000 + n);
        cursor = strstr(cursor, frame);
        CHECK(cursor != NULL);
        cursor += strlen(frame);
    }
    CHECK(strstr(cursor, "кадр ") == NULL && strstr(text, "кадр 1048 ") == NULL);
}

int main(void) {
    check_modes();
    check_reconfiguration();
    check_warmup();
    check_trace(0);
    check_trace((uint64_t)INT32_MAX - 56);
    check_trace((uint64_t)UINT32_MAX - 56);
    check_trace((uint64_t)INT64_MAX - 56);
    check_trace(UINT64_MAX - 56);
    puts("PASS: NVENC modes, limits, refusals, reordered warmup, signed/unsigned trace wrap and late completion");
    return 0;
}
