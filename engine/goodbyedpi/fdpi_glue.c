/*
 * FinalDPI hooks for goodbyedpi.c (MIT, FinalDPI contributors). See fdpi_glue.h.
 * This is the only fdpi_* file that talks to WinDivert, so it is not part of the
 * unit tests; the decisions it applies live in fdpi_packet.c / fdpi_lists.c.
 */
#include <windows.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "windivert.h"
#include "fdpi_glue.h"
#include "fdpi_autoadd.h"

#define FDPI_PACKET_MAX 0xFFFF

static const char *g_manifest = NULL;
static int g_opt_autoadd = 0;
static int g_opt_observe = 0;
static HANDLE g_observe_handle = NULL;

static void fail(int code, const char *msg) {
    printf("FinalDPI: %s\n", msg);
    fflush(stdout);
    exit(code);
}

void fdpi_handle_option(int opt, const char *arg) {
    switch (opt) {
        case FDPI_OPT_MANIFEST:
            g_manifest = arg;
            break;
        case FDPI_OPT_AUTOADD:
            g_opt_autoadd = 1;
            break;
        case FDPI_OPT_OBSERVE:
            g_opt_observe = 1;
            g_opt_autoadd = 1;
            break;
        case FDPI_OPT_SELFTEST:
            exit(fdpi_lists_selftest(arg));
        default:
            break;
    }
}

void fdpi_print_usage(void) {
    puts("FinalDPI options:\n"
    " --fdpi-manifest <file>   act only on the FinalDPI list generation named in <file>\n"
    "                          (hosts with subdomains, ^exact hosts, IPs/CIDRs, never-touch\n"
    "                          lists), reloaded live when <file> changes. Replaces --blacklist;\n"
    "                          cannot be combined with -q/-9, --blacklist, --allow-no-sni,\n"
    "                          --dns-addr or --dnsv6-addr.\n"
    " --fdpi-autoadd           print \"autohost <host>\" when an unlisted host fails 3 times in a\n"
    "                          row (TCP RST before data, or 3 retransmits), <= 60 s apart.\n"
    " --fdpi-observe           modify no packets; only auto-add detection (implies\n"
    "                          --fdpi-autoadd, needs --fdpi-manifest).\n"
    " --fdpi-selftest-lists <file>  load the lists, print timings, reload on change until\n"
    "                          stdin closes. Never opens WinDivert.\n");
}

void fdpi_after_options(int *do_blacklist, int do_allow_no_sni, int do_block_quic,
                        int do_dns_redirect) {
    if (!g_manifest) {
        if (g_opt_autoadd || g_opt_observe)
            fail(FDPI_EXIT_USAGE, "--fdpi-autoadd and --fdpi-observe need --fdpi-manifest");
        return;                                  /* upstream behaviour */
    }
    if (!g_opt_observe) {
        /* Paths that cannot be scoped to the lists are refused rather than run globally. */
        if (*do_blacklist)
            fail(FDPI_EXIT_USAGE, "--fdpi-manifest replaces --blacklist; do not pass both");
        if (do_allow_no_sni)
            fail(FDPI_EXIT_USAGE, "--allow-no-sni would touch unlisted traffic; not allowed with --fdpi-manifest");
        if (do_block_quic)
            fail(FDPI_EXIT_USAGE, "-q/-9 block QUIC for every site; not allowed with --fdpi-manifest");
        if (do_dns_redirect)
            fail(FDPI_EXIT_USAGE, "--dns-addr/--dnsv6-addr redirect all DNS; not allowed with --fdpi-manifest");
    }
    if (!fdpi_lists_load_manifest(g_manifest))
        fail(FDPI_EXIT_LISTS, "cannot load the lists named by --fdpi-manifest");
    if (!fdpi_lists_start_watcher(g_manifest))
        fail(FDPI_EXIT_LISTS, "cannot start the list watcher");
    fdpi_set_mode(1, g_opt_autoadd);
    *do_blacklist = 1;
    if (g_opt_observe)
        puts("FinalDPI: observe-only mode, no packet is modified");
    else if (g_opt_autoadd)
        puts("FinalDPI: auto-add detection on");
}

int fdpi_observe_only(void) {
    return g_opt_observe && g_manifest;
}

void fdpi_extend_filter(char **filter) {
    char *ext;
    size_t n;
    if (!fdpi_autoadd_mode() || g_opt_observe) return;
    n = strlen(*filter) + sizeof(FDPI_FILTER_INBOUND) + 16;
    ext = malloc(n);
    if (!ext) fail(FDPI_EXIT_DIVERT, "out of memory");
    snprintf(ext, n, "(%s) or %s", *filter, FDPI_FILTER_INBOUND);
    free(*filter);
    *filter = ext;
}

void fdpi_on_packet(const void *pkt, UINT len, int outbound) {
    if (fdpi_autoadd_mode())
        fdpi_observe_packet(pkt, len, outbound, GetTickCount64());
}

UINT64 fdpi_passive_flags(UINT64 upstream_flags) {
    return fdpi_lists_mode() ? (upstream_flags & ~(UINT64)WINDIVERT_FLAG_DROP) : upstream_flags;
}

/* Passive-DPI packets (inbound RSTs with a DPI-like IP ID) come here instead of
 * being dropped in the driver; only those of listed flows/IPs are dropped. */
static DWORD WINAPI passive_gate_main(LPVOID arg) {
    HANDLE h = arg;
    static char packet[FDPI_PACKET_MAX];
    UINT len = 0;
    WINDIVERT_ADDRESS addr;
    for (;;) {
        if (!WinDivertRecv(h, packet, sizeof(packet), &len, &addr)) {
            if (GetLastError() == ERROR_INSUFFICIENT_BUFFER) continue;
            break;                               /* handle closed or shut down */
        }
        if (fdpi_gate_inbound(packet, len))
            continue;                            /* listed: drop, as upstream does */
        WinDivertSend(h, packet, len, NULL, &addr);
    }
    return 0;
}

void fdpi_start_passive_gate(HANDLE passive_filter) {
    HANDLE t;
    if (!fdpi_lists_mode() || !passive_filter) return;
    t = CreateThread(NULL, 0, passive_gate_main, passive_filter, 0, NULL);
    if (!t) fail(FDPI_EXIT_DIVERT, "cannot start the passive-DPI gate");
    CloseHandle(t);
}

static void observe_sigint(int sig) {
    (void)sig;
    if (g_observe_handle) {
        WinDivertShutdown(g_observe_handle, WINDIVERT_SHUTDOWN_BOTH);
        WinDivertClose(g_observe_handle);
    }
    exit(EXIT_SUCCESS);
}

int fdpi_observe_run(void) {
    static char packet[FDPI_PACKET_MAX];
    UINT len = 0;
    WINDIVERT_ADDRESS addr;
    HANDLE h = WinDivertOpen(FDPI_FILTER_OBSERVE, WINDIVERT_LAYER_NETWORK, 0,
                             WINDIVERT_FLAG_SNIFF | WINDIVERT_FLAG_RECV_ONLY);
    if (h == INVALID_HANDLE_VALUE) {
        printf("FinalDPI: cannot open the observe filter (error %lu)\n", GetLastError());
        fflush(stdout);
        return FDPI_EXIT_DIVERT;
    }
    g_observe_handle = h;
    signal(SIGINT, observe_sigint);
    puts("Filter activated, FinalDPI observe-only mode is now running!");
    fflush(stdout);
    for (;;) {
        if (!WinDivertRecv(h, packet, sizeof(packet), &len, &addr)) {
            if (GetLastError() == ERROR_INSUFFICIENT_BUFFER) continue;
            break;
        }
        fdpi_observe_packet(packet, len, addr.Outbound, GetTickCount64());
    }
    return 0;
}
