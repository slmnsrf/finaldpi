/*
 * FinalDPI auto-add detection (MIT, FinalDPI contributors).
 *
 * Tracks flows to hosts that are on no list. A flow fails when, after its
 * ClientHello/HTTP request, a TCP RST arrives before any server data, or the
 * request is retransmitted 3 times with no server data. Server data resets the
 * host's count. When a host fails 3 times in a row with at most 60 s between
 * consecutive failures, "autohost <host>" is emitted once (stdout, flushed).
 */
#ifndef FDPI_AUTOADD_H
#define FDPI_AUTOADD_H

#include <stddef.h>
#include <stdint.h>

#define FDPI_AUTOADD_THRESHOLD    3
#define FDPI_AUTOADD_MAX_GAP_MS   60000u
#define FDPI_AUTOADD_RETRANSMITS  3
#define FDPI_AUTOADD_FLOWS        4096
#define FDPI_AUTOADD_HOSTS        1024

/* Outbound ClientHello / HTTP request of a host. Ignored if the host is on the
 * bypass or exclude list, or is not a dotted host name. Seeing the same pending
 * flow again counts as a retransmit. */
void fdpi_autoadd_on_client_hello(uint64_t flow_key, const char *host, size_t len, uint64_t now_ms);
/* Inbound packet of a tracked flow. */
void fdpi_autoadd_on_inbound(uint64_t flow_key, int is_rst, int has_payload, uint64_t now_ms);
/* Retransmitted request of a tracked flow. */
void fdpi_autoadd_on_retransmit(uint64_t flow_key, uint64_t now_ms);

/* Test hook: receives each emitted host instead of stdout. NULL restores. */
void fdpi_autoadd_set_emitter(void (*fn)(const char *host));
/* Forgets all flows and hosts (tests). */
void fdpi_autoadd_reset(void);

#endif
