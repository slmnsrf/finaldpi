/*
 * FinalDPI auto-add detection (MIT, FinalDPI contributors). See fdpi_autoadd.h.
 * Fixed-size tables with least-recently-used eviction; linear scans are fine at
 * this size because only request starts, RSTs and first server bytes arrive here.
 */
#include <windows.h>
#include <stdio.h>
#include <string.h>
#include "fdpi_autoadd.h"
#include "fdpi_lists.h"

#define HOST_MAX 253

enum flow_state { FLOW_FREE = 0, FLOW_PENDING, FLOW_DONE };

typedef struct {
    uint64_t key;
    uint64_t last;            /* last activity, for LRU */
    int host;                 /* index into g_hosts */
    uint32_t host_serial;     /* g_hosts[host].serial when linked */
    uint8_t state;
    uint8_t retransmits;
} flow_t;

typedef struct {
    char name[HOST_MAX + 1];
    uint64_t last_used;
    uint64_t last_fail;
    uint32_t serial;          /* changes when the slot is reused */
    uint8_t failures;
    uint8_t emitted;
    uint8_t used;
} host_t;

static flow_t g_flows[FDPI_AUTOADD_FLOWS];
static host_t g_hosts[FDPI_AUTOADD_HOSTS];
static uint32_t g_serial = 0;
static SRWLOCK g_lock = SRWLOCK_INIT;
static void (*g_emit)(const char *host) = NULL;

void fdpi_autoadd_set_emitter(void (*fn)(const char *host)) {
    g_emit = fn;
}

void fdpi_autoadd_reset(void) {
    AcquireSRWLockExclusive(&g_lock);
    memset(g_flows, 0, sizeof(g_flows));
    memset(g_hosts, 0, sizeof(g_hosts));
    ReleaseSRWLockExclusive(&g_lock);
}

static void emit(const char *host) {
    if (g_emit) {
        g_emit(host);
    } else {
        printf("autohost %s\n", host);
        fflush(stdout);
    }
}

/* Lower-case, no trailing dot, [a-z0-9-_.], at least one dot. */
static int norm(const char *host, size_t len, char *out) {
    size_t i;
    int dot = 0;
    if (!host) return 0;
    while (len && host[len - 1] == '.') len--;
    if (len == 0 || len > HOST_MAX || host[0] == '.') return 0;
    for (i = 0; i < len; i++) {
        char c = host[i];
        if (c >= 'A' && c <= 'Z') c = (char)(c + ('a' - 'A'));
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.'))
            return 0;
        if (c == '.') dot = 1;
        out[i] = c;
    }
    out[len] = '\0';
    return dot;
}

static flow_t *find_flow(uint64_t key) {
    int i;
    for (i = 0; i < FDPI_AUTOADD_FLOWS; i++)
        if (g_flows[i].state != FLOW_FREE && g_flows[i].key == key)
            return &g_flows[i];
    return NULL;
}

static flow_t *new_flow(void) {
    int i, victim = 0;
    for (i = 0; i < FDPI_AUTOADD_FLOWS; i++) {
        if (g_flows[i].state == FLOW_FREE) return &g_flows[i];
        if (g_flows[i].last < g_flows[victim].last) victim = i;
    }
    return &g_flows[victim];
}

static int host_slot(const char *name, uint64_t now) {
    int i, victim = -1;
    for (i = 0; i < FDPI_AUTOADD_HOSTS; i++) {
        if (g_hosts[i].used && strcmp(g_hosts[i].name, name) == 0) {
            g_hosts[i].last_used = now;
            return i;
        }
    }
    for (i = 0; i < FDPI_AUTOADD_HOSTS; i++) {
        if (!g_hosts[i].used) { victim = i; break; }
        if (victim < 0 || g_hosts[i].last_used < g_hosts[victim].last_used) victim = i;
    }
    memset(&g_hosts[victim], 0, sizeof(g_hosts[victim]));
    strcpy(g_hosts[victim].name, name);
    g_hosts[victim].used = 1;
    g_hosts[victim].last_used = now;
    g_hosts[victim].serial = ++g_serial;
    return victim;
}

static host_t *flow_host(const flow_t *f) {
    host_t *h = &g_hosts[f->host];
    return (h->used && h->serial == f->host_serial) ? h : NULL;
}

/* Returns the host name to emit, or NULL. */
static const char *host_failure(host_t *h, uint64_t now) {
    if (h->failures > 0 && now - h->last_fail > FDPI_AUTOADD_MAX_GAP_MS)
        h->failures = 0;                      /* too long since the last one: start over */
    if (h->failures < 255) h->failures++;
    h->last_fail = now;
    h->last_used = now;
    if (h->failures >= FDPI_AUTOADD_THRESHOLD && !h->emitted) {
        h->emitted = 1;
        return h->name;
    }
    return NULL;
}

static const char *flow_failed(flow_t *f, uint64_t now) {
    host_t *h = flow_host(f);
    f->state = FLOW_DONE;
    return h ? host_failure(h, now) : NULL;
}

static const char *retransmit_locked(flow_t *f, uint64_t now) {
    f->last = now;
    if (f->state != FLOW_PENDING) return NULL;
    if (f->retransmits < 255) f->retransmits++;
    if (f->retransmits >= FDPI_AUTOADD_RETRANSMITS)
        return flow_failed(f, now);
    return NULL;
}

void fdpi_autoadd_on_client_hello(uint64_t flow_key, const char *host, size_t len, uint64_t now_ms) {
    char name[HOST_MAX + 1], out_name[HOST_MAX + 1];
    const char *to_emit = NULL;
    flow_t *f;
    if (!norm(host, len, name)) return;
    if (fdpi_host_is_listed_or_excluded(name, strlen(name))) return;

    AcquireSRWLockExclusive(&g_lock);
    f = find_flow(flow_key);
    if (f) {
        host_t *h = flow_host(f);
        if (h && strcmp(h->name, name) == 0) {
            to_emit = retransmit_locked(f, now_ms);   /* same request again */
            goto done;
        }
    }
    if (!f) f = new_flow();
    memset(f, 0, sizeof(*f));
    f->key = flow_key;
    f->last = now_ms;
    f->host = host_slot(name, now_ms);
    f->host_serial = g_hosts[f->host].serial;
    f->state = FLOW_PENDING;
done:
    if (to_emit) strcpy(out_name, to_emit);
    ReleaseSRWLockExclusive(&g_lock);
    if (to_emit) emit(out_name);
}

void fdpi_autoadd_on_retransmit(uint64_t flow_key, uint64_t now_ms) {
    char out_name[HOST_MAX + 1];
    const char *to_emit = NULL;
    flow_t *f;
    AcquireSRWLockExclusive(&g_lock);
    f = find_flow(flow_key);
    if (f) to_emit = retransmit_locked(f, now_ms);
    if (to_emit) strcpy(out_name, to_emit);
    ReleaseSRWLockExclusive(&g_lock);
    if (to_emit) emit(out_name);
}

void fdpi_autoadd_on_inbound(uint64_t flow_key, int is_rst, int has_payload, uint64_t now_ms) {
    char out_name[HOST_MAX + 1];
    const char *to_emit = NULL;
    flow_t *f;
    AcquireSRWLockExclusive(&g_lock);
    f = find_flow(flow_key);
    if (f && f->state == FLOW_PENDING) {
        f->last = now_ms;
        if (has_payload) {
            host_t *h = flow_host(f);
            f->state = FLOW_DONE;
            if (h) h->failures = 0;           /* the site answered: not blocked */
        } else if (is_rst) {
            to_emit = flow_failed(f, now_ms);
        }
    }
    if (to_emit) strcpy(out_name, to_emit);
    ReleaseSRWLockExclusive(&g_lock);
    if (to_emit) emit(out_name);
}
