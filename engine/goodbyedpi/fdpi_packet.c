/*
 * FinalDPI packet-path decisions (MIT, FinalDPI contributors). See fdpi_packet.h.
 */
#include <windows.h>
#include <string.h>
#include "fdpi_packet.h"
#include "fdpi_autoadd.h"

#define TOUCHED_SLOTS 4096u               /* power of two */
#define TOUCHED_TTL_MS 120000u

static volatile LONG g_lists_mode = 0;
static volatile LONG g_autoadd_mode = 0;

typedef struct { uint64_t key; uint64_t at; } touched_t;
static touched_t g_touched[TOUCHED_SLOTS];
static SRWLOCK g_touched_lock = SRWLOCK_INIT;

void fdpi_set_mode(int lists, int autoadd) {
    InterlockedExchange(&g_lists_mode, lists ? 1 : 0);
    InterlockedExchange(&g_autoadd_mode, autoadd ? 1 : 0);
}

int fdpi_lists_mode(void) { return g_lists_mode != 0; }
int fdpi_autoadd_mode(void) { return g_autoadd_mode != 0; }

static uint16_t be16(const uint8_t *b) { return (uint16_t)((b[0] << 8) | b[1]); }

/* ---------- parsing ---------- */

int fdpi_parse_packet(const void *pkt, size_t len, struct fdpi_pkt *out) {
    const uint8_t *b = pkt;
    size_t off, total, doff;
    uint8_t proto;

    memset(out, 0, sizeof(*out));
    if (!pkt || len < 20) return 0;
    if ((b[0] >> 4) == 4) {
        size_t ihl = (size_t)(b[0] & 0x0F) * 4;
        if (ihl < 20 || len < ihl) return 0;
        total = be16(b + 2);
        if (total < ihl || total > len) return 0;
        if ((be16(b + 6) & 0x1FFF) != 0) return 0;     /* non-first fragment */
        proto = b[9];
        memcpy(&out->src[0], b + 12, 4);
        memcpy(&out->dst[0], b + 16, 4);
        off = ihl;
    } else if ((b[0] >> 4) == 6) {
        if (len < 40) return 0;
        total = 40 + (size_t)be16(b + 4);
        if (total > len) return 0;
        proto = b[6];
        off = 40;
        /* hop-by-hop, routing, destination options */
        while (proto == 0 || proto == 43 || proto == 60) {
            if (off + 8 > total) return 0;
            proto = b[off];
            off += ((size_t)b[off + 1] + 1) * 8;
        }
        if (off > total) return 0;
        out->v6 = 1;
        memcpy(out->src, b + 8, 16);
        memcpy(out->dst, b + 24, 16);
    } else {
        return 0;
    }
    if (proto != 6 || off + 20 > total) return 0;
    doff = (size_t)(b[off + 12] >> 4) * 4;
    if (doff < 20 || off + doff > total) return 0;
    out->sport = be16(b + off);
    out->dport = be16(b + off + 2);
    out->flags = b[off + 13];
    out->payload = b + off + doff;
    out->payload_len = total - off - doff;
    return 1;
}

int fdpi_tls_sni(const uint8_t *p, size_t n, const char **host, size_t *hlen) {
    size_t off, end, ext_end;
    if (n < 9 || p[0] != 0x16 || p[1] != 0x03 || p[5] != 0x01) return 0;
    end = 5 + (size_t)be16(p + 3);              /* record end */
    if (end > n) end = n;                       /* rest may be in later segments */
    off = 9 + 2 + 32;                           /* handshake hdr, version, random */
    if (off + 1 > end) return 0;
    off += 1 + p[off];                          /* session id */
    if (off + 2 > end) return 0;
    off += 2 + be16(p + off);                   /* cipher suites */
    if (off + 1 > end) return 0;
    off += 1 + p[off];                          /* compression methods */
    if (off + 2 > end) return 0;
    ext_end = off + 2 + be16(p + off);
    off += 2;
    if (ext_end > end) ext_end = end;
    while (off + 4 <= ext_end) {
        uint16_t type = be16(p + off), elen = be16(p + off + 2);
        off += 4;
        if (type == 0x0000) {
            size_t list_end, nlen;
            if (off + 2 > ext_end) return 0;
            list_end = off + 2 + be16(p + off);
            off += 2;
            if (list_end > ext_end) list_end = ext_end;
            if (off + 3 > list_end || p[off] != 0) return 0;
            nlen = be16(p + off + 1);
            off += 3;
            if (nlen == 0 || off + nlen > list_end) return 0;
            *host = (const char *)(p + off);
            *hlen = nlen;
            return 1;
        }
        off += elen;
    }
    return 0;
}

static int starts_with_method(const uint8_t *p, size_t n) {
    static const char *const methods[] = {
        "GET ", "POST ", "HEAD ", "PUT ", "DELETE ", "CONNECT ", "OPTIONS ", "PATCH "
    };
    size_t i;
    for (i = 0; i < sizeof(methods) / sizeof(*methods); i++) {
        size_t ml = strlen(methods[i]);
        if (n >= ml && memcmp(p, methods[i], ml) == 0) return 1;
    }
    return 0;
}

int fdpi_http_host(const uint8_t *p, size_t n, const char **host, size_t *hlen) {
    size_t i;
    if (!starts_with_method(p, n)) return 0;
    for (i = 0; i + 7 <= n; i++) {
        size_t s, e;
        if (p[i] != '\r' || p[i + 1] != '\n') continue;
        if ((p[i + 2] | 0x20) != 'h' || (p[i + 3] | 0x20) != 'o' ||
            (p[i + 4] | 0x20) != 's' || (p[i + 5] | 0x20) != 't' || p[i + 6] != ':')
            continue;
        s = i + 7;
        while (s < n && (p[s] == ' ' || p[s] == '\t')) s++;
        e = s;
        while (e < n && p[e] != '\r' && p[e] != '\n' && p[e] != ':' && p[e] != ' ') e++;
        if (e == n || e == s) return 0;           /* value cut off or empty */
        *host = (const char *)(p + s);
        *hlen = e - s;
        return 1;
    }
    return 0;
}

uint64_t fdpi_flow_key(const struct fdpi_pkt *pk, int outbound) {
    const uint8_t *remote = (const uint8_t *)(outbound ? pk->dst : pk->src);
    uint16_t rport = outbound ? pk->dport : pk->sport;
    uint16_t lport = outbound ? pk->sport : pk->dport;
    uint64_t h = 1469598103934665603ull;          /* FNV-1a */
    size_t i, alen = pk->v6 ? 16 : 4;
    h = (h ^ (uint64_t)(pk->v6 ? 6 : 4)) * 1099511628211ull;
    for (i = 0; i < alen; i++) h = (h ^ remote[i]) * 1099511628211ull;
    h = (h ^ (uint64_t)(rport >> 8)) * 1099511628211ull;
    h = (h ^ (uint64_t)(rport & 0xFF)) * 1099511628211ull;
    h = (h ^ (uint64_t)(lport >> 8)) * 1099511628211ull;
    h = (h ^ (uint64_t)(lport & 0xFF)) * 1099511628211ull;
    return h ? h : 1;
}

/* ---------- touched flows (for inbound drops of passive-DPI mode) ---------- */

static void remember_touched(uint64_t key) {
    touched_t *t = &g_touched[key & (TOUCHED_SLOTS - 1)];
    AcquireSRWLockExclusive(&g_touched_lock);
    t->key = key;
    t->at = GetTickCount64();
    ReleaseSRWLockExclusive(&g_touched_lock);
}

static int was_touched(uint64_t key) {
    const touched_t *t = &g_touched[key & (TOUCHED_SLOTS - 1)];
    int r;
    AcquireSRWLockShared(&g_touched_lock);
    r = t->key == key && GetTickCount64() - t->at <= TOUCHED_TTL_MS;
    ReleaseSRWLockShared(&g_touched_lock);
    return r;
}

void fdpi_flows_reset(void) {
    AcquireSRWLockExclusive(&g_touched_lock);
    memset(g_touched, 0, sizeof(g_touched));
    ReleaseSRWLockExclusive(&g_touched_lock);
}

/* ---------- gates ---------- */

enum fdpi_verdict fdpi_gate_outbound(const void *pkt, size_t len, const char *host, size_t hlen) {
    struct fdpi_pkt pk;
    enum fdpi_verdict v;
    if (!fdpi_parse_packet(pkt, len, &pk)) return FDPI_SKIP;
    if (!host || !hlen) {
        /* Upstream could not read a host; try ourselves so the whitelist holds. */
        if (!fdpi_tls_sni(pk.payload, pk.payload_len, &host, &hlen) &&
            !fdpi_http_host(pk.payload, pk.payload_len, &host, &hlen)) {
            host = NULL;
            hlen = 0;
        }
    }
    v = fdpi_decide(host, hlen, pk.dst, pk.v6);
    if (v == FDPI_TOUCH)
        remember_touched(fdpi_flow_key(&pk, 1));
    return v;
}

int fdpi_gate_inbound(const void *pkt, size_t len) {
    struct fdpi_pkt pk;
    if (!fdpi_parse_packet(pkt, len, &pk)) return 0;
    if (was_touched(fdpi_flow_key(&pk, 0))) return 1;
    return fdpi_decide(NULL, 0, pk.src, pk.v6) == FDPI_TOUCH;
}

/* ---------- auto-add observation ---------- */

static int is_local(const struct fdpi_pkt *pk, const uint32_t *addr) {
    const uint8_t *a = (const uint8_t *)addr;
    if (!pk->v6) {
        return a[0] == 10 || a[0] == 127 || a[0] == 0 ||
               (a[0] == 172 && (a[1] & 0xF0) == 16) ||
               (a[0] == 192 && a[1] == 168) ||
               (a[0] == 169 && a[1] == 254);
    }
    {
        static const uint8_t loop6[16] = { 0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,1 };
        return memcmp(a, loop6, 16) == 0 ||
               (a[0] & 0xFE) == 0xFC ||                  /* fc00::/7 */
               (a[0] == 0xFE && (a[1] & 0xC0) == 0x80);  /* fe80::/10 */
    }
}

static int web_port(uint16_t p) {
    return p == 443 || p == 80;
}

void fdpi_observe_packet(const void *pkt, size_t len, int outbound, uint64_t now_ms) {
    struct fdpi_pkt pk;
    if (!g_autoadd_mode || !fdpi_parse_packet(pkt, len, &pk)) return;
    if (outbound) {
        const char *host = NULL;
        size_t hlen = 0;
        if (!web_port(pk.dport) || pk.payload_len == 0) return;
        if (!fdpi_tls_sni(pk.payload, pk.payload_len, &host, &hlen) &&
            !fdpi_http_host(pk.payload, pk.payload_len, &host, &hlen))
            return;
        if (is_local(&pk, pk.dst)) return;
        if (fdpi_ip_is_excluded(pk.dst, pk.v6)) return;          /* user said never touch */
        if (fdpi_decide(host, hlen, pk.dst, pk.v6) == FDPI_TOUCH) return;  /* already listed */
        fdpi_autoadd_on_client_hello(fdpi_flow_key(&pk, 1), host, hlen, now_ms);
    } else {
        int rst = (pk.flags & FDPI_TCP_RST) != 0;
        if (!web_port(pk.sport)) return;
        if (!rst && pk.payload_len == 0) return;
        /* an RST counts as an RST even if it carries bytes */
        fdpi_autoadd_on_inbound(fdpi_flow_key(&pk, 0), rst, !rst && pk.payload_len > 0, now_ms);
    }
}
