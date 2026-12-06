/*
 * FinalDPI list generations for GoodbyeDPI (MIT, FinalDPI contributors).
 * See fdpi_lists.h for the file layout and the decision rule.
 *
 * Memory: each list file is read whole into one buffer that becomes the string
 * arena (lines are cut in place); hosts are a sorted array of pointers into it
 * (binary search per label), IPs are merged sorted ranges (binary search).
 * ~450k hosts cost the file size plus 8 bytes per host.
 */
#define PSAPI_VERSION 2
#include <windows.h>
#include <psapi.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "fdpi_lists.h"

#define FDPI_HOST_MAX 253
#define FDPI_LIST_MAX_BYTES (512u * 1024u * 1024u)
#define FDPI_MANIFEST_MAX 128

typedef struct {
    char *arena;              /* the file contents, cut into NUL-terminated names */
    char **names;             /* [0, nsuffix): suffix entries; [nsuffix, nsuffix+nexact): exact */
    size_t nsuffix, nexact;
} host_set;

typedef struct { uint32_t lo, hi; } v4range;
typedef struct { uint64_t h, l; } u128;
typedef struct { u128 lo, hi; } v6range;

typedef struct {
    v4range *v4; size_t n4;
    v6range *v6; size_t n6;
    size_t entries;           /* lines accepted, before merging */
} ip_set;

struct fdpi_gen {
    unsigned long number;
    host_set hosts, hosts_exclude;
    ip_set ips, ips_exclude, ips_soft;
};

typedef struct {
    char name[FDPI_MANIFEST_MAX + 1];
    FILETIME mtime;
    ULONGLONG size;
    int present;
} manifest_sig;

static SRWLOCK g_lock = SRWLOCK_INIT;          /* guards g_cur: shared lookups, exclusive swap */
static struct fdpi_gen *g_cur = NULL;
static SRWLOCK g_reload_lock = SRWLOCK_INIT;   /* serialises loads; guards stats + last sig */
static struct fdpi_load_stats g_stats;
static manifest_sig g_last_sig;
static void (*g_out)(const char *line) = NULL;

static HANDLE g_watch_thread = NULL;
static HANDLE g_watch_stop = NULL;
static char g_watch_path[MAX_PATH];
static volatile LONG g_poll_ms = 250;
static volatile LONG g_watch_verbose = 0;

/* ---------- output ---------- */

static void out(const char *fmt, ...) __attribute__((format(__MINGW_PRINTF_FORMAT, 1, 2)));
static void out(const char *fmt, ...) {
    char line[600];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(line, sizeof(line), fmt, ap);
    va_end(ap);
    if (g_out) {
        g_out(line);
    } else {
        printf("%s\n", line);
        fflush(stdout);
    }
}

void fdpi_lists_set_output(void (*fn)(const char *line)) {
    g_out = fn;
}

static double qpc_ms(void) {
    LARGE_INTEGER f, c;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&c);
    return (double)c.QuadPart * 1000.0 / (double)f.QuadPart;
}

/* ---------- file reading ---------- */

/* Reads a whole file, NUL-terminated. Opens with full sharing so the service can
 * rename or delete files while we read. */
static char *read_all(const char *path, size_t *len_out, size_t max, DWORD *err) {
    HANDLE h = CreateFileA(path, GENERIC_READ,
                           FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           NULL, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, NULL);
    LARGE_INTEGER sz;
    char *buf;
    size_t len, got = 0;

    *err = 0;
    if (h == INVALID_HANDLE_VALUE) {
        *err = GetLastError();
        return NULL;
    }
    if (!GetFileSizeEx(h, &sz) || sz.QuadPart < 0 || (ULONGLONG)sz.QuadPart > max) {
        *err = ERROR_FILE_TOO_LARGE;
        CloseHandle(h);
        return NULL;
    }
    len = (size_t)sz.QuadPart;
    buf = malloc(len + 1);
    if (!buf) {
        *err = ERROR_NOT_ENOUGH_MEMORY;
        CloseHandle(h);
        return NULL;
    }
    while (got < len) {
        DWORD chunk = (len - got) > 0x40000000u ? 0x40000000u : (DWORD)(len - got);
        DWORD n = 0;
        if (!ReadFile(h, buf + got, chunk, &n, NULL) || n == 0) {
            *err = GetLastError() ? GetLastError() : ERROR_HANDLE_EOF;
            free(buf);
            CloseHandle(h);
            return NULL;
        }
        got += n;
    }
    CloseHandle(h);
    buf[len] = '\0';
    *len_out = len;
    return buf;
}

/* ---------- hosts ---------- */

static int host_char_ok(char c) {
    return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.';
}

static char lower(char c) {
    return (c >= 'A' && c <= 'Z') ? (char)(c + ('a' - 'A')) : c;
}

/* Normalises a host for lookup into out[FDPI_HOST_MAX + 1]. 0 if not a host name. */
static int norm_host(const char *host, size_t len, char *out_buf) {
    size_t i;
    if (!host) return 0;
    while (len && host[len - 1] == '.') len--;
    if (len == 0 || len > FDPI_HOST_MAX) return 0;
    for (i = 0; i < len; i++) {
        char c = lower(host[i]);
        if (!host_char_ok(c)) return 0;
        out_buf[i] = c;
    }
    out_buf[len] = '\0';
    if (out_buf[0] == '.') return 0;
    return 1;
}

static int cmp_names(const void *a, const void *b) {
    const char *const *x = a;
    const char *const *y = b;
    return strcmp(*x, *y);
}

static size_t sort_unique(char **v, size_t n) {
    size_t i, w = 0;
    if (n == 0) return 0;
    qsort(v, n, sizeof(*v), cmp_names);
    for (i = 1; i < n; i++)
        if (strcmp(v[i], v[w]) != 0)
            v[++w] = v[i];
    return w + 1;
}

static int in_sorted(char *const *v, size_t n, const char *key) {
    size_t lo = 0, hi = n;
    while (lo < hi) {
        size_t mid = lo + (hi - lo) / 2;
        int c = strcmp(v[mid], key);
        if (c == 0) return 1;
        if (c < 0) lo = mid + 1;
        else hi = mid;
    }
    return 0;
}

/* host (normalised) or any parent is a suffix entry, or host is an exact entry. */
static int host_set_match(const host_set *hs, const char *h) {
    const char *p = h;
    if (hs->nexact && in_sorted(hs->names + hs->nsuffix, hs->nexact, h))
        return 1;
    while (p) {
        if (in_sorted(hs->names, hs->nsuffix, p))
            return 1;
        p = strchr(p, '.');
        if (p) p++;
    }
    return 0;
}

static void host_set_free(host_set *hs) {
    free(hs->names);
    free(hs->arena);
    memset(hs, 0, sizeof(*hs));
}

/* Next line of buf as [*s, *e) with comments and surrounding blanks removed.
 * Returns 0 at the end. */
static int next_line(char **cursor, char *end, char **s, char **e, char **line_end) {
    char *p = *cursor, *nl, *hash;
    if (p >= end) return 0;
    nl = memchr(p, '\n', (size_t)(end - p));
    *line_end = nl ? nl : end;
    *cursor = nl ? nl + 1 : end;
    *s = p;
    *e = *line_end;
    hash = memchr(*s, '#', (size_t)(*e - *s));
    if (hash) *e = hash;
    while (*s < *e && (**s == ' ' || **s == '\t' || **s == '\r')) (*s)++;
    while (*e > *s && ((*e)[-1] == ' ' || (*e)[-1] == '\t' || (*e)[-1] == '\r')) (*e)--;
    return 1;
}

static void skip_bom(char **p, char *end) {
    if (end - *p >= 3 && (unsigned char)(*p)[0] == 0xEF &&
        (unsigned char)(*p)[1] == 0xBB && (unsigned char)(*p)[2] == 0xBF)
        *p += 3;
}

/* Parses a hosts file in place. strict: a bad line fails the whole file
 * (exclude lists); otherwise bad lines are skipped and counted. include lists
 * also refuse single-label names (a bare TLD would match half the web). */
static int parse_hosts(char *buf, size_t len, host_set *hs, int strict, size_t *skipped,
                       char *err, size_t errlen) {
    char *cursor = buf, *end = buf + len, *s, *e, *le;
    size_t lines = 1, i, lineno = 0, nsuf = 0, nex = 0, cap;
    char **v;

    for (i = 0; i < len; i++)
        if (buf[i] == '\n') lines++;
    cap = lines;
    v = malloc(cap * sizeof(*v));
    if (!v) {
        snprintf(err, errlen, "out of memory");
        return 0;
    }
    skip_bom(&cursor, end);
    while (next_line(&cursor, end, &s, &e, &le)) {
        int exact = 0, ok = 1;
        char *p;
        lineno++;
        if (s == e) continue;
        if (*s == '^') { exact = 1; s++; }
        else if (e - s > 2 && s[0] == '*' && s[1] == '.') s += 2;
        while (e > s && e[-1] == '.') e--;
        if (e == s || e - s > FDPI_HOST_MAX || *s == '.') ok = 0;
        for (p = s; ok && p < e; p++) {
            *p = lower(*p);
            if (!host_char_ok(*p) || (*p == '.' && p + 1 < e && p[1] == '.')) ok = 0;
        }
        if (ok && !strict && !memchr(s, '.', (size_t)(e - s))) ok = 0;
        if (!ok) {
            if (strict) {
                snprintf(err, errlen, "bad host on line %llu", (unsigned long long)lineno);
                free(v);
                return 0;
            }
            (*skipped)++;
            continue;
        }
        *e = '\0';
        /* suffix entries fill from the front, exact ones from the back */
        if (exact) v[cap - 1 - nex++] = s;
        else v[nsuf++] = s;
    }
    /* exact entries go right after the suffix entries, each block sorted */
    if (nex)
        memmove(v + nsuf, v + cap - nex, nex * sizeof(*v));
    i = sort_unique(v, nsuf);
    if (nex && i < nsuf)
        memmove(v + i, v + nsuf, nex * sizeof(*v));
    nsuf = i;
    nex = sort_unique(v + nsuf, nex);
    if (nsuf + nex < cap) {
        char **shrunk = realloc(v, (nsuf + nex ? nsuf + nex : 1) * sizeof(*v));
        if (shrunk) v = shrunk;
    }
    hs->arena = buf;
    hs->names = v;
    hs->nsuffix = nsuf;
    hs->nexact = nex;
    return 1;
}

/* ---------- IPs ---------- */

static int parse_u(const char **p, unsigned long max, int base, int maxdigits, unsigned long *out_v) {
    unsigned long v = 0;
    int n = 0;
    while (n < maxdigits) {
        char c = **p;
        int d;
        if (c >= '0' && c <= '9') d = c - '0';
        else if (base == 16 && c >= 'a' && c <= 'f') d = c - 'a' + 10;
        else if (base == 16 && c >= 'A' && c <= 'F') d = c - 'A' + 10;
        else break;
        v = v * (unsigned long)base + (unsigned long)d;
        if (v > max) return 0;
        (*p)++;
        n++;
    }
    if (n == 0) return 0;
    *out_v = v;
    return 1;
}

static int parse_v4(const char **p, uint8_t out_b[4]) {
    int i;
    for (i = 0; i < 4; i++) {
        unsigned long v;
        const char *start;
        if (i && *(*p)++ != '.') return 0;
        start = *p;
        if (!parse_u(p, 255, 10, 3, &v)) return 0;
        if (*p - start > 1 && *start == '0') return 0;   /* no octal-looking octets */
        out_b[i] = (uint8_t)v;
    }
    return 1;
}

static int parse_v6(const char **p, uint8_t out_b[16]) {
    uint16_t words[8];
    int n = 0, gap = -1, i;
    const char *s = *p;

    if (s[0] == ':') {
        if (s[1] != ':') return 0;
        gap = 0;
        s += 2;
    }
    while (*s && *s != '/' && n < 8) {
        const char *q = s;
        unsigned long v;
        /* embedded IPv4 tail */
        while (*q && *q != ':' && *q != '/' && *q != '.') q++;
        if (*q == '.') {
            uint8_t b4[4];
            if (n > 6) return 0;
            if (!parse_v4(&s, b4)) return 0;
            words[n++] = (uint16_t)((b4[0] << 8) | b4[1]);
            words[n++] = (uint16_t)((b4[2] << 8) | b4[3]);
            break;
        }
        if (!parse_u(&s, 0xFFFF, 16, 4, &v)) return 0;
        words[n++] = (uint16_t)v;
        if (*s == ':') {
            if (s[1] == ':') {
                if (gap >= 0) return 0;
                gap = n;
                s += 2;
            } else {
                s++;
                if (!*s || *s == '/') return 0;
            }
        } else {
            break;
        }
    }
    if (gap < 0 && n != 8) return 0;
    if (gap >= 0 && n > 7) return 0;
    memset(out_b, 0, 16);
    if (gap < 0) {
        for (i = 0; i < 8; i++) {
            out_b[2 * i] = (uint8_t)(words[i] >> 8);
            out_b[2 * i + 1] = (uint8_t)(words[i] & 0xFF);
        }
    } else {
        int tail = n - gap;
        for (i = 0; i < gap; i++) {
            out_b[2 * i] = (uint8_t)(words[i] >> 8);
            out_b[2 * i + 1] = (uint8_t)(words[i] & 0xFF);
        }
        for (i = 0; i < tail; i++) {
            int dst = 8 - tail + i;
            out_b[2 * dst] = (uint8_t)(words[gap + i] >> 8);
            out_b[2 * dst + 1] = (uint8_t)(words[gap + i] & 0xFF);
        }
    }
    *p = s;
    return 1;
}

int fdpi_parse_cidr(const char *s, int *is_v6, uint8_t addr[16], int *prefix) {
    const char *p = s;
    int v6 = strchr(s, ':') != NULL;
    unsigned long pfx;

    memset(addr, 0, 16);
    if (v6) {
        if (!parse_v6(&p, addr)) return 0;
    } else {
        if (!parse_v4(&p, addr)) return 0;
    }
    if (*p == '/') {
        p++;
        if (!parse_u(&p, v6 ? 128 : 32, 10, 3, &pfx)) return 0;
    } else {
        pfx = v6 ? 128 : 32;
    }
    if (*p != '\0') return 0;
    *is_v6 = v6;
    *prefix = (int)pfx;
    return 1;
}

static uint32_t be32_at(const uint8_t *b) {
    return ((uint32_t)b[0] << 24) | ((uint32_t)b[1] << 16) | ((uint32_t)b[2] << 8) | b[3];
}

static uint64_t be64_at(const uint8_t *b) {
    return ((uint64_t)be32_at(b) << 32) | be32_at(b + 4);
}

static int cmp_v4(const void *a, const void *b) {
    const v4range *x = a, *y = b;
    return x->lo < y->lo ? -1 : x->lo > y->lo;
}

static int u128_lt(u128 a, u128 b) {
    return a.h < b.h || (a.h == b.h && a.l < b.l);
}

static int u128_le(u128 a, u128 b) {
    return !u128_lt(b, a);
}

static int cmp_v6(const void *a, const void *b) {
    const v6range *x = a, *y = b;
    return u128_lt(x->lo, y->lo) ? -1 : u128_lt(y->lo, x->lo);
}

static size_t merge_v4(v4range *r, size_t n) {
    size_t i, w = 0;
    if (!n) return 0;
    qsort(r, n, sizeof(*r), cmp_v4);
    for (i = 1; i < n; i++) {
        if (r[w].hi == 0xFFFFFFFFu || r[i].lo <= r[w].hi + 1) {
            if (r[i].hi > r[w].hi) r[w].hi = r[i].hi;
        } else {
            r[++w] = r[i];
        }
    }
    return w + 1;
}

static size_t merge_v6(v6range *r, size_t n) {
    size_t i, w = 0;
    if (!n) return 0;
    qsort(r, n, sizeof(*r), cmp_v6);
    for (i = 1; i < n; i++) {
        u128 next = r[w].hi;
        int all = (next.h == UINT64_MAX && next.l == UINT64_MAX);
        if (!all) {
            next.l++;
            if (next.l == 0) next.h++;
        }
        if (all || u128_le(r[i].lo, next)) {
            if (u128_lt(r[w].hi, r[i].hi)) r[w].hi = r[i].hi;
        } else {
            r[++w] = r[i];
        }
    }
    return w + 1;
}

static int parse_ips(char *buf, size_t len, ip_set *is, int strict, size_t *skipped,
                     char *err, size_t errlen) {
    char *cursor = buf, *end = buf + len, *s, *e, *le;
    size_t lines = 1, i, lineno = 0, n4 = 0, n6 = 0;

    for (i = 0; i < len; i++)
        if (buf[i] == '\n') lines++;
    is->v4 = malloc(lines * sizeof(*is->v4));
    is->v6 = malloc(lines * sizeof(*is->v6));
    if (!is->v4 || !is->v6) {
        snprintf(err, errlen, "out of memory");
        return 0;
    }
    skip_bom(&cursor, end);
    while (next_line(&cursor, end, &s, &e, &le)) {
        uint8_t a[16];
        int v6 = 0, pfx = 0, ok;
        lineno++;
        if (s == e) continue;
        *e = '\0';
        ok = fdpi_parse_cidr(s, &v6, a, &pfx);
        /* An include list must never cover everything (0.0.0.0/0, ::/0). */
        if (ok && !strict && pfx == 0) ok = 0;
        if (!ok) {
            if (strict) {
                snprintf(err, errlen, "bad address on line %llu", (unsigned long long)lineno);
                return 0;
            }
            (*skipped)++;
            continue;
        }
        if (!v6) {
            uint32_t x = be32_at(a);
            uint32_t mask = pfx == 0 ? 0 : 0xFFFFFFFFu << (32 - pfx);
            is->v4[n4].lo = x & mask;
            is->v4[n4].hi = (x & mask) | ~mask;
            n4++;
        } else {
            u128 x = { be64_at(a), be64_at(a + 8) }, m;
            m.h = pfx >= 64 ? UINT64_MAX : (pfx == 0 ? 0 : UINT64_MAX << (64 - pfx));
            m.l = pfx <= 64 ? 0 : (pfx >= 128 ? UINT64_MAX : UINT64_MAX << (128 - pfx));
            is->v6[n6].lo.h = x.h & m.h;
            is->v6[n6].lo.l = x.l & m.l;
            is->v6[n6].hi.h = (x.h & m.h) | ~m.h;
            is->v6[n6].hi.l = (x.l & m.l) | ~m.l;
            n6++;
        }
        is->entries++;
    }
    is->n4 = merge_v4(is->v4, n4);
    is->n6 = merge_v6(is->v6, n6);
    return 1;
}

static int ip_set_has(const ip_set *is, const uint32_t *ip, int is_v6) {
    const uint8_t *b = (const uint8_t *)ip;
    size_t lo = 0, hi;
    if (!is_v6) {
        uint32_t x = be32_at(b);
        hi = is->n4;
        /* last range with lo <= x */
        while (lo < hi) {
            size_t mid = lo + (hi - lo) / 2;
            if (is->v4[mid].lo <= x) lo = mid + 1;
            else hi = mid;
        }
        return lo > 0 && x <= is->v4[lo - 1].hi;
    } else {
        u128 x = { be64_at(b), be64_at(b + 8) };
        hi = is->n6;
        while (lo < hi) {
            size_t mid = lo + (hi - lo) / 2;
            if (u128_le(is->v6[mid].lo, x)) lo = mid + 1;
            else hi = mid;
        }
        return lo > 0 && u128_le(x, is->v6[lo - 1].hi);
    }
}

static void ip_set_free(ip_set *is) {
    free(is->v4);
    free(is->v6);
    memset(is, 0, sizeof(*is));
}

/* ---------- generations ---------- */

static void gen_free(struct fdpi_gen *g) {
    if (!g) return;
    host_set_free(&g->hosts);
    host_set_free(&g->hosts_exclude);
    ip_set_free(&g->ips);
    ip_set_free(&g->ips_exclude);
    ip_set_free(&g->ips_soft);
    free(g);
}

/* "gen-<1..9 digits>" -> number; 0 if the name is not acceptable. */
static unsigned long gen_number_of(const char *name) {
    const char *p = name + 4;
    unsigned long v = 0;
    int n = 0;
    if (strncmp(name, "gen-", 4) != 0) return 0;
    while (*p >= '0' && *p <= '9' && n < 9) {
        v = v * 10 + (unsigned long)(*p - '0');
        p++;
        n++;
    }
    if (n == 0 || *p != '\0') return 0;
    return v;
}

/* Reads manifest signature (mtime/size) and its trimmed contents. */
static int read_manifest(const char *path, manifest_sig *sig, DWORD *err) {
    WIN32_FILE_ATTRIBUTE_DATA fad;
    size_t len = 0;
    char *buf, *s, *e;

    memset(sig, 0, sizeof(*sig));
    if (!GetFileAttributesExA(path, GetFileExInfoStandard, &fad)) {
        *err = GetLastError();
        return 0;
    }
    buf = read_all(path, &len, FDPI_MANIFEST_MAX, err);
    if (!buf) return 0;
    s = buf;
    e = buf + len;
    skip_bom(&s, e);
    while (s < e && (*s == ' ' || *s == '\t' || *s == '\r' || *s == '\n')) s++;
    while (e > s && (e[-1] == ' ' || e[-1] == '\t' || e[-1] == '\r' || e[-1] == '\n')) e--;
    memcpy(sig->name, s, (size_t)(e - s));
    sig->name[e - s] = '\0';
    sig->mtime = fad.ftLastWriteTime;
    sig->size = ((ULONGLONG)fad.nFileSizeHigh << 32) | fad.nFileSizeLow;
    sig->present = 1;
    free(buf);
    return 1;
}

static int sig_equal(const manifest_sig *a, const manifest_sig *b) {
    return a->present == b->present && a->size == b->size &&
           a->mtime.dwLowDateTime == b->mtime.dwLowDateTime &&
           a->mtime.dwHighDateTime == b->mtime.dwHighDateTime &&
           strcmp(a->name, b->name) == 0;
}

static const char *const k_files[5] = {
    "hosts.txt", "hosts-exclude.txt", "ips.txt", "ips-exclude.txt", "ips-soft-exclude.txt"
};

static struct fdpi_gen *gen_build(const char *manifest_path, const char *name,
                                  struct fdpi_load_stats *st, char *err, size_t errlen) {
    char dir[MAX_PATH], path[MAX_PATH];
    const char *slash1 = strrchr(manifest_path, '\\'), *slash2 = strrchr(manifest_path, '/');
    const char *slash = slash1 > slash2 ? slash1 : slash2;
    struct fdpi_gen *g;
    int i;

    if (slash) snprintf(dir, sizeof(dir), "%.*s", (int)(slash - manifest_path), manifest_path);
    else snprintf(dir, sizeof(dir), ".");

    g = calloc(1, sizeof(*g));
    if (!g) {
        snprintf(err, errlen, "out of memory");
        return NULL;
    }
    g->number = gen_number_of(name);
    for (i = 0; i < 5; i++) {
        size_t len = 0;
        DWORD werr = 0;
        char *buf, ferr[96];
        int ok;
        if (snprintf(path, sizeof(path), "%s\\%s\\%s", dir, name, k_files[i]) >= (int)sizeof(path)) {
            snprintf(err, errlen, "path too long");
            gen_free(g);
            return NULL;
        }
        buf = read_all(path, &len, FDPI_LIST_MAX_BYTES, &werr);
        if (!buf) {
            snprintf(err, errlen, "cannot read %s\\%s (error %lu)", name, k_files[i], werr);
            gen_free(g);
            return NULL;
        }
        ferr[0] = '\0';
        switch (i) {
            case 0: ok = parse_hosts(buf, len, &g->hosts, 0, &st->skipped_lines, ferr, sizeof(ferr)); break;
            case 1: ok = parse_hosts(buf, len, &g->hosts_exclude, 1, &st->skipped_lines, ferr, sizeof(ferr)); break;
            case 2: ok = parse_ips(buf, len, &g->ips, 0, &st->skipped_lines, ferr, sizeof(ferr)); free(buf); break;
            case 3: ok = parse_ips(buf, len, &g->ips_exclude, 1, &st->skipped_lines, ferr, sizeof(ferr)); free(buf); break;
            default: ok = parse_ips(buf, len, &g->ips_soft, 1, &st->skipped_lines, ferr, sizeof(ferr)); free(buf); break;
        }
        if (!ok) {
            if (i < 2) free(buf);
            snprintf(err, errlen, "%s\\%s: %s", name, k_files[i], ferr);
            gen_free(g);
            return NULL;
        }
    }
    st->generation = g->number;
    st->hosts = g->hosts.nsuffix + g->hosts.nexact;
    st->hosts_exclude = g->hosts_exclude.nsuffix + g->hosts_exclude.nexact;
    st->ips = g->ips.entries;
    st->ips_exclude = g->ips_exclude.entries;
    st->ips_soft_exclude = g->ips_soft.entries;
    return g;
}

/* Loads with g_reload_lock held. sig_out receives what was read from the manifest. */
static int load_locked(const char *manifest_path, manifest_sig *sig_out) {
    struct fdpi_load_stats st;
    struct fdpi_gen *g, *old;
    char err[300];
    DWORD werr = 0;
    double t0, t1, t2;
    unsigned long keep;

    memset(&st, 0, sizeof(st));
    memset(sig_out, 0, sizeof(*sig_out));
    AcquireSRWLockShared(&g_lock);
    keep = g_cur ? g_cur->number : 0;
    ReleaseSRWLockShared(&g_lock);

    t0 = qpc_ms();
    if (!read_manifest(manifest_path, sig_out, &werr)) {
        out("lists error: cannot read manifest %s (error %lu); keeping generation %lu",
            manifest_path, werr, keep);
        return 0;
    }
    if (!gen_number_of(sig_out->name)) {
        out("lists error: manifest names no valid generation (\"%.40s\"); keeping generation %lu",
            sig_out->name, keep);
        return 0;
    }
    g = gen_build(manifest_path, sig_out->name, &st, err, sizeof(err));
    if (!g) {
        out("lists error: %s; keeping generation %lu", err, keep);
        return 0;
    }
    t1 = qpc_ms();
    AcquireSRWLockExclusive(&g_lock);
    old = g_cur;
    g_cur = g;
    ReleaseSRWLockExclusive(&g_lock);
    gen_free(old);
    t2 = qpc_ms();

    st.build_ms = t1 - t0;
    st.swap_ms = t2 - t1;
    g_stats = st;
    out("lists loaded: generation %lu, %llu hosts, %llu ips",
        st.generation, (unsigned long long)st.hosts, (unsigned long long)st.ips);
    return 1;
}

int fdpi_lists_load_manifest(const char *manifest_path) {
    manifest_sig sig;
    int ok;
    AcquireSRWLockExclusive(&g_reload_lock);
    ok = load_locked(manifest_path, &sig);
    g_last_sig = sig;
    ReleaseSRWLockExclusive(&g_reload_lock);
    return ok;
}

void fdpi_lists_last_stats(struct fdpi_load_stats *st) {
    AcquireSRWLockShared(&g_reload_lock);
    *st = g_stats;
    ReleaseSRWLockShared(&g_reload_lock);
}

unsigned long fdpi_lists_generation(void) {
    unsigned long n;
    AcquireSRWLockShared(&g_lock);
    n = g_cur ? g_cur->number : 0;
    ReleaseSRWLockShared(&g_lock);
    return n;
}

/* ---------- decisions ---------- */

enum fdpi_verdict fdpi_decide_in(const fdpi_gen *g, const char *host, size_t host_len,
                                 const uint32_t *dst_ip, int is_ipv6) {
    char h[FDPI_HOST_MAX + 1];
    int known;
    if (!g) return FDPI_SKIP;
    if (dst_ip && ip_set_has(&g->ips_exclude, dst_ip, is_ipv6))
        return FDPI_SKIP;
    known = norm_host(host, host_len, h);
    if (known) {
        if (host_set_match(&g->hosts_exclude, h)) return FDPI_SKIP;
        if (host_set_match(&g->hosts, h)) return FDPI_TOUCH;
    }
    if (dst_ip && ip_set_has(&g->ips, dst_ip, is_ipv6)) {
        if (!known && ip_set_has(&g->ips_soft, dst_ip, is_ipv6))
            return FDPI_SKIP;
        return FDPI_TOUCH;
    }
    return FDPI_SKIP;
}

enum fdpi_verdict fdpi_decide(const char *host, size_t host_len,
                              const uint32_t *dst_ip, int is_ipv6) {
    enum fdpi_verdict v;
    AcquireSRWLockShared(&g_lock);
    v = fdpi_decide_in(g_cur, host, host_len, dst_ip, is_ipv6);
    ReleaseSRWLockShared(&g_lock);
    return v;
}

int fdpi_host_is_listed_or_excluded(const char *host, size_t len) {
    char h[FDPI_HOST_MAX + 1];
    int r = 0;
    if (!norm_host(host, len, h)) return 0;
    AcquireSRWLockShared(&g_lock);
    if (g_cur)
        r = host_set_match(&g_cur->hosts_exclude, h) || host_set_match(&g_cur->hosts, h);
    ReleaseSRWLockShared(&g_lock);
    return r;
}

int fdpi_ip_is_excluded(const uint32_t *dst_ip, int is_ipv6) {
    int r = 0;
    if (!dst_ip) return 0;
    AcquireSRWLockShared(&g_lock);
    if (g_cur)
        r = ip_set_has(&g_cur->ips_exclude, dst_ip, is_ipv6) ||
            ip_set_has(&g_cur->ips_soft, dst_ip, is_ipv6);
    ReleaseSRWLockShared(&g_lock);
    return r;
}

const fdpi_gen *fdpi_lists_acquire(void) {
    AcquireSRWLockShared(&g_lock);
    return g_cur;
}

void fdpi_lists_release(void) {
    ReleaseSRWLockShared(&g_lock);
}

unsigned long fdpi_gen_number(const fdpi_gen *g) {
    return g ? g->number : 0;
}

/* ---------- watcher ---------- */

void fdpi_lists_set_poll_ms(unsigned int ms) {
    InterlockedExchange(&g_poll_ms, (LONG)(ms ? ms : 1));
}

static DWORD WINAPI watch_main(LPVOID arg) {
    manifest_sig last, now;
    int retries = 0, last_ok = 1;
    (void)arg;

    AcquireSRWLockShared(&g_reload_lock);
    last = g_last_sig;
    ReleaseSRWLockShared(&g_reload_lock);

    while (WaitForSingleObject(g_watch_stop, (DWORD)g_poll_ms) == WAIT_TIMEOUT) {
        DWORD werr = 0;
        double t0, t1;
        manifest_sig got;
        int ok;
        if (!read_manifest(g_watch_path, &now, &werr))
            continue;                       /* mid-rename or briefly locked: next poll */
        if (sig_equal(&now, &last) && (last_ok || retries >= 3))
            continue;
        if (sig_equal(&now, &last)) retries++;
        else retries = 0;
        t0 = qpc_ms();
        AcquireSRWLockExclusive(&g_reload_lock);
        ok = load_locked(g_watch_path, &got);
        g_last_sig = got;
        ReleaseSRWLockExclusive(&g_reload_lock);
        t1 = qpc_ms();
        last = got.present ? got : now;
        last_ok = ok;
        if (ok && g_watch_verbose) {
            struct fdpi_load_stats st;
            fdpi_lists_last_stats(&st);
            out("selftest: generation %lu applied %.0f ms after the change was seen "
                "(build %.0f ms, swap %.1f ms)", st.generation, t1 - t0, st.build_ms, st.swap_ms);
        }
    }
    return 0;
}

int fdpi_lists_start_watcher(const char *manifest_path) {
    if (g_watch_thread) return 1;
    if (strlen(manifest_path) >= sizeof(g_watch_path)) return 0;
    strcpy(g_watch_path, manifest_path);
    g_watch_stop = CreateEventA(NULL, TRUE, FALSE, NULL);
    if (!g_watch_stop) return 0;
    g_watch_thread = CreateThread(NULL, 0, watch_main, NULL, 0, NULL);
    if (!g_watch_thread) {
        CloseHandle(g_watch_stop);
        g_watch_stop = NULL;
        return 0;
    }
    return 1;
}

void fdpi_lists_stop_watcher(void) {
    if (!g_watch_thread) return;
    SetEvent(g_watch_stop);
    WaitForSingleObject(g_watch_thread, INFINITE);
    CloseHandle(g_watch_thread);
    CloseHandle(g_watch_stop);
    g_watch_thread = NULL;
    g_watch_stop = NULL;
}

void fdpi_lists_reset(void) {
    struct fdpi_gen *old;
    fdpi_lists_stop_watcher();
    AcquireSRWLockExclusive(&g_reload_lock);
    AcquireSRWLockExclusive(&g_lock);
    old = g_cur;
    g_cur = NULL;
    ReleaseSRWLockExclusive(&g_lock);
    gen_free(old);
    memset(&g_stats, 0, sizeof(g_stats));
    memset(&g_last_sig, 0, sizeof(g_last_sig));
    ReleaseSRWLockExclusive(&g_reload_lock);
}

/* ---------- selftest (never opens WinDivert) ---------- */

static double working_set_mb(void) {
    PROCESS_MEMORY_COUNTERS pmc;
    memset(&pmc, 0, sizeof(pmc));
    if (!GetProcessMemoryInfo(GetCurrentProcess(), &pmc, sizeof(pmc))) return 0;
    return (double)pmc.WorkingSetSize / (1024.0 * 1024.0);
}

int fdpi_lists_selftest(const char *manifest_path) {
    double t0, t1, ws0, ws1;
    struct fdpi_load_stats st;
    char line[64];

    out("selftest: lists only; WinDivert is not opened");
    ws0 = working_set_mb();
    t0 = qpc_ms();
    if (!fdpi_lists_load_manifest(manifest_path))
        return 21;
    t1 = qpc_ms();
    ws1 = working_set_mb();
    fdpi_lists_last_stats(&st);
    out("selftest: initial load %.0f ms (build %.0f ms, swap %.1f ms), "
        "%llu hosts, %llu exclusions, working set +%.1f MB (%.1f MB total)",
        t1 - t0, st.build_ms, st.swap_ms, (unsigned long long)st.hosts,
        (unsigned long long)st.hosts_exclude, ws1 - ws0, ws1);
    InterlockedExchange(&g_watch_verbose, 1);
    if (!fdpi_lists_start_watcher(manifest_path)) {
        out("selftest: cannot start the watcher");
        return 21;
    }
    out("selftest: watching %s every %ld ms; close stdin or send \"q\" to stop",
        manifest_path, (long)g_poll_ms);
    while (fgets(line, sizeof(line), stdin)) {
        if (line[0] == 'q') break;
    }
    fdpi_lists_stop_watcher();
    out("selftest: done, generation %lu, working set %.1f MB", fdpi_lists_generation(), working_set_mb());
    return 0;
}
