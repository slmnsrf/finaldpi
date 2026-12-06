/*
 * FinalDPI hooks called from goodbyedpi.c (MIT, FinalDPI contributors).
 * With no --fdpi-* flag every hook is a no-op or falls back to upstream
 * behaviour, so upstream GoodbyeDPI is unchanged.
 */
#ifndef FDPI_GLUE_H
#define FDPI_GLUE_H

#include <windows.h>
#include "fdpi_lists.h"
#include "fdpi_packet.h"

#define FDPI_EXIT_USAGE 20
#define FDPI_EXIT_LISTS 21
#define FDPI_EXIT_DIVERT 22

#define FDPI_OPT_MANIFEST 0x1001
#define FDPI_OPT_AUTOADD  0x1002
#define FDPI_OPT_OBSERVE  0x1003
#define FDPI_OPT_SELFTEST 0x1004

#define FDPI_LONG_OPTIONS \
    {"fdpi-manifest",       required_argument, 0, FDPI_OPT_MANIFEST }, \
    {"fdpi-autoadd",        no_argument,       0, FDPI_OPT_AUTOADD  }, \
    {"fdpi-observe",        no_argument,       0, FDPI_OPT_OBSERVE  }, \
    {"fdpi-selftest-lists", required_argument, 0, FDPI_OPT_SELFTEST },

/* Inbound packets auto-add needs: RST, or the first bytes of a server reply
 * (TLS handshake/alert record, "HTTP"). Rare, so diverting them costs little. */
#define FDPI_FILTER_INBOUND \
    "(inbound and tcp and !impostor and !loopback and " \
    "(tcp.SrcPort == 443 or tcp.SrcPort == 80) and " \
    "(tcp.Rst or (tcp.PayloadLength >= 4 and (" \
    "(tcp.Payload[0] == 0x16 and tcp.Payload[1] == 0x03) or " \
    "(tcp.Payload[0] == 0x15 and tcp.Payload[1] == 0x03) or " \
    "tcp.Payload32[0] == 0x48545450))))"

/* Observe-only (sniffed, never diverted): outbound ClientHello / HTTP request
 * starts, plus FDPI_FILTER_INBOUND. */
#define FDPI_FILTER_OBSERVE \
    "(outbound and tcp and !impostor and !loopback and " \
    "(tcp.DstPort == 443 or tcp.DstPort == 80) and tcp.PayloadLength > 5 and (" \
    "(tcp.Payload[0] == 0x16 and tcp.Payload[1] == 0x03 and tcp.Payload[5] == 0x01) or " \
    "tcp.Payload32[0] == 0x47455420 or tcp.Payload32[0] == 0x504F5354 or " \
    "tcp.Payload32[0] == 0x48454144)) or " FDPI_FILTER_INBOUND

/* Option parsing (cases FDPI_OPT_*). --fdpi-selftest-lists exits here. */
void fdpi_handle_option(int opt, const char *arg);
void fdpi_print_usage(void);
/* After all options: validates combinations, loads the manifest, starts the
 * watcher and turns blacklist mode on. Exits on error. */
void fdpi_after_options(int *do_blacklist, int do_allow_no_sni, int do_block_quic,
                        int do_dns_redirect);
int fdpi_observe_only(void);
/* Observe-only engine loop (sniff handle). Returns the process exit code. */
int fdpi_observe_run(void);
/* Appends FDPI_FILTER_INBOUND to the main filter when auto-add is on. */
void fdpi_extend_filter(char **filter);
/* Passive-DPI filter flags: upstream drops in the driver; with lists the packets
 * come to user mode and only listed flows are dropped (fdpi_start_passive_gate). */
UINT64 fdpi_passive_flags(UINT64 upstream_flags);
void fdpi_start_passive_gate(HANDLE passive_filter);
/* Auto-add observation of each packet the main loop receives. */
void fdpi_on_packet(const void *pkt, UINT len, int outbound);

/* Upstream's host checks, routed through fdpi_decide when --fdpi-manifest is set. */
#define FDPI_CHECK_HOST(pkt, len, host, hlen) \
    (fdpi_lists_mode() ? fdpi_gate_outbound((pkt), (len), (host), (hlen)) == FDPI_TOUCH \
                       : blackwhitelist_check_hostname((host), (hlen)))
#define FDPI_CHECK_NO_HOST(pkt, len) \
    (fdpi_lists_mode() && fdpi_gate_outbound((pkt), (len), NULL, 0) == FDPI_TOUCH)
#define FDPI_MAY_TOUCH_INBOUND(pkt, len) \
    (!fdpi_lists_mode() || fdpi_gate_inbound((pkt), (len)))

#endif
