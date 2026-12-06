/*
 * FinalDPI filter check (MIT, FinalDPI contributors).
 * Compiles the fdpi WinDivert filter strings and evaluates them against synthetic
 * packets with WinDivertHelperCompileFilter / WinDivertHelperEvalFilter. Both are
 * user-mode helpers in WinDivert.dll: no driver is loaded, no handle is opened,
 * no admin rights are needed. Opt-in (needs WinDivert.dll): mingw32-make filtercheck
 */
#include <stdio.h>
#include <string.h>
#include "windivert.h"
#include "../fdpi_glue.h"

/* WinDivert.dll is loaded from engine/windivert/x64 by path, only for these
 * three helpers. */
typedef BOOL (*compile_fn)(const char *, WINDIVERT_LAYER, char *, UINT, const char **, UINT *);
typedef BOOL (*eval_fn)(const char *, const VOID *, UINT, const WINDIVERT_ADDRESS *);
typedef BOOL (*csum_fn)(PVOID, UINT, WINDIVERT_ADDRESS *, UINT64);
static compile_fn p_compile;
static eval_fn p_eval;
static csum_fn p_csum;
#define WinDivertHelperCompileFilter p_compile
#define WinDivertHelperEvalFilter p_eval
#define WinDivertHelperCalcChecksums p_csum

static int load_helpers(void) {
    char path[MAX_PATH], *slash;
    HMODULE m;
    GetModuleFileNameA(NULL, path, sizeof(path));
    slash = strrchr(path, '\\');
    if (!slash) return 0;
    snprintf(slash + 1, sizeof(path) - (size_t)(slash + 1 - path), "..\\..\\windivert\\x64\\WinDivert.dll");
    m = LoadLibraryA(path);
    if (!m) {
        printf("cannot load %s (error %lu)\n", path, GetLastError());
        return 0;
    }
    p_compile = (compile_fn)(void (*)(void))GetProcAddress(m, "WinDivertHelperCompileFilter");
    p_eval = (eval_fn)(void (*)(void))GetProcAddress(m, "WinDivertHelperEvalFilter");
    p_csum = (csum_fn)(void (*)(void))GetProcAddress(m, "WinDivertHelperCalcChecksums");
    return p_compile && p_eval && p_csum;
}

static int failures = 0;

static void compile(const char *name, const char *filter) {
    const char *err = NULL;
    UINT pos = 0;
    if (!WinDivertHelperCompileFilter(filter, WINDIVERT_LAYER_NETWORK, NULL, 0, &err, &pos)) {
        printf("FAIL compile %s: %s at %u\n", name, err ? err : "?", pos);
        failures++;
    } else {
        printf("ok   compile %s\n", name);
    }
}

static size_t v4pkt(UINT8 *b, const UINT8 src[4], const UINT8 dst[4], UINT16 sport, UINT16 dport,
                    UINT8 flags, const void *payload, size_t plen) {
    size_t total = 40 + plen;
    memset(b, 0, 40);
    b[0] = 0x45; b[2] = (UINT8)(total >> 8); b[3] = (UINT8)total; b[6] = 0x40; b[8] = 64; b[9] = 6;
    memcpy(b + 12, src, 4); memcpy(b + 16, dst, 4);
    b[20] = (UINT8)(sport >> 8); b[21] = (UINT8)sport; b[22] = (UINT8)(dport >> 8); b[23] = (UINT8)dport;
    b[32] = 5 << 4; b[33] = flags; b[34] = 0xFF;
    if (plen) memcpy(b + 40, payload, plen);
    WinDivertHelperCalcChecksums(b, (UINT)total, NULL, 0);
    return total;
}

static void eval(const char *name, const char *filter, const UINT8 *pkt, size_t len, int outbound, int want) {
    WINDIVERT_ADDRESS addr;
    int got;
    memset(&addr, 0, sizeof(addr));
    addr.Layer = WINDIVERT_LAYER_NETWORK;
    addr.Outbound = outbound ? 1 : 0;
    got = WinDivertHelperEvalFilter(filter, pkt, (UINT)len, &addr) ? 1 : 0;
    if (got != want) {
        printf("FAIL eval %s: got %d want %d\n", name, got, want);
        failures++;
    } else {
        printf("ok   eval %s\n", name);
    }
}

int main(void) {
    static const UINT8 local[4] = { 192, 168, 1, 20 }, remote[4] = { 198, 51, 100, 10 };
    static const UINT8 hello[] = { 0x16, 0x03, 0x01, 0x02, 0x00, 0x01, 0x00, 0x01, 0xfc, 0x03, 0x03 };
    static const UINT8 server_hello[] = { 0x16, 0x03, 0x03, 0x00, 0x7a, 0x02, 0x00 };
    static const UINT8 alert[] = { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x28 };
    static const UINT8 appdata[] = { 0x17, 0x03, 0x03, 0x00, 0x20, 0xaa, 0xbb };
    static const char http_req[] = "GET / HTTP/1.1\r\nHost: a.example\r\n\r\n";
    static const char http_resp[] = "HTTP/1.1 200 OK\r\n\r\n";
    UINT8 p[256];
    size_t n;

    if (!load_helpers()) return 2;
    compile("FDPI_FILTER_INBOUND", FDPI_FILTER_INBOUND);
    compile("FDPI_FILTER_OBSERVE", FDPI_FILTER_OBSERVE);
    compile("main or inbound", "(tcp and outbound and (tcp.DstPort == 443 or tcp.DstPort == 80)) or " FDPI_FILTER_INBOUND);

    n = v4pkt(p, remote, local, 443, 50000, 0x14, NULL, 0);                     /* RST+ACK */
    eval("inbound RST", FDPI_FILTER_INBOUND, p, n, 0, 1);
    eval("observe: inbound RST", FDPI_FILTER_OBSERVE, p, n, 0, 1);
    n = v4pkt(p, remote, local, 8443, 50000, 0x14, NULL, 0);
    eval("inbound RST other port", FDPI_FILTER_INBOUND, p, n, 0, 0);
    n = v4pkt(p, remote, local, 443, 50000, 0x18, server_hello, sizeof(server_hello));
    eval("inbound ServerHello", FDPI_FILTER_INBOUND, p, n, 0, 1);
    n = v4pkt(p, remote, local, 443, 50000, 0x18, alert, sizeof(alert));
    eval("inbound TLS alert", FDPI_FILTER_INBOUND, p, n, 0, 1);
    n = v4pkt(p, remote, local, 443, 50000, 0x18, appdata, sizeof(appdata));
    eval("inbound app data (not diverted)", FDPI_FILTER_INBOUND, p, n, 0, 0);
    n = v4pkt(p, remote, local, 80, 50000, 0x18, http_resp, strlen(http_resp));
    eval("inbound HTTP response", FDPI_FILTER_INBOUND, p, n, 0, 1);
    n = v4pkt(p, remote, local, 443, 50000, 0x10, NULL, 0);
    eval("inbound bare ACK (not diverted)", FDPI_FILTER_INBOUND, p, n, 0, 0);

    n = v4pkt(p, local, remote, 50000, 443, 0x18, hello, sizeof(hello));
    eval("observe: outbound ClientHello", FDPI_FILTER_OBSERVE, p, n, 1, 1);
    eval("inbound filter ignores outbound", FDPI_FILTER_INBOUND, p, n, 1, 0);
    n = v4pkt(p, local, remote, 50000, 80, 0x18, http_req, strlen(http_req));
    eval("observe: outbound HTTP GET", FDPI_FILTER_OBSERVE, p, n, 1, 1);
    n = v4pkt(p, local, remote, 50000, 443, 0x18, appdata, sizeof(appdata));
    eval("observe: outbound app data (not sniffed)", FDPI_FILTER_OBSERVE, p, n, 1, 0);
    n = v4pkt(p, local, remote, 50000, 443, 0x10, NULL, 0);
    eval("observe: outbound bare ACK (not sniffed)", FDPI_FILTER_OBSERVE, p, n, 1, 0);

    if (failures) {
        printf("FAILED %d\n", failures);
        return 1;
    }
    printf("ALL PASS\n");
    return 0;
}
