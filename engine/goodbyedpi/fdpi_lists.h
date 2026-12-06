/*
 * FinalDPI list generations for GoodbyeDPI (MIT, FinalDPI contributors).
 *
 * A manifest file holds one line, the name of a generation directory next to it
 * ("gen-<n>"). The directory holds hosts.txt, hosts-exclude.txt, ips.txt,
 * ips-exclude.txt and ips-soft-exclude.txt. A loaded generation is immutable;
 * lookups hold an SRWLOCK shared, a reload builds the next generation off-lock and
 * swaps it in under the exclusive lock, then frees the old one.
 */
#ifndef FDPI_LISTS_H
#define FDPI_LISTS_H

#include <stddef.h>
#include <stdint.h>

enum fdpi_verdict { FDPI_SKIP = 0, FDPI_TOUCH = 1 };

/* Loads the generation named in the manifest and makes it current. Returns 1 on
 * success and prints "lists loaded: generation G, N hosts, M ips". On failure
 * returns 0, prints "lists error: ...", and the previous generation stays. */
int fdpi_lists_load_manifest(const char *manifest_path);

/*
 * Decision for one connection. host may be NULL (unknown, e.g. no SNI); it is
 * matched case-insensitively, a trailing dot ignored. dst_ip is the remote address
 * in network byte order: dst_ip[0] for IPv4, dst_ip[0..3] for IPv6; may be NULL.
 *   1. IP in ips-exclude                                   -> SKIP
 *   2. host (or a parent) in hosts-exclude                 -> SKIP
 *   3. host (or a parent) in hosts                         -> TOUCH
 *   4. IP in ips: host unknown -> TOUCH unless the IP is in ips-soft-exclude;
 *                 host known (on no list)                  -> TOUCH
 *   5. otherwise                                           -> SKIP
 * "^name" entries match the name only, not its subdomains. No generation -> SKIP.
 */
enum fdpi_verdict fdpi_decide(const char *host, size_t host_len,
                              const uint32_t *dst_ip, int is_ipv6);

/* 1 if host (or a parent) is on hosts or hosts-exclude. Used by auto-add. */
int fdpi_host_is_listed_or_excluded(const char *host, size_t len);
/* 1 if the IP is in ips-exclude or ips-soft-exclude. Used by auto-add. */
int fdpi_ip_is_excluded(const uint32_t *dst_ip, int is_ipv6);

/* Background thread: polls the manifest (generation name + mtime/size) and
 * reloads on change. Returns 1 if started. */
int fdpi_lists_start_watcher(const char *manifest_path);
void fdpi_lists_stop_watcher(void);
void fdpi_lists_set_poll_ms(unsigned int ms);   /* default 250 */

/* Current generation number, 0 if none. */
unsigned long fdpi_lists_generation(void);

struct fdpi_load_stats {
    unsigned long generation;
    size_t hosts, hosts_exclude, ips, ips_exclude, ips_soft_exclude;
    size_t skipped_lines;     /* bad lines skipped in include lists */
    double build_ms;          /* read + parse + sort, off-lock */
    double swap_ms;           /* exclusive-lock swap + free of the old generation */
};
/* Stats of the last successful load. */
void fdpi_lists_last_stats(struct fdpi_load_stats *out);

/* Where ack/error lines go; default prints to stdout and flushes. NULL restores. */
void fdpi_lists_set_output(void (*fn)(const char *line));

/* Frees the current generation (tests, shutdown). Stops the watcher first. */
void fdpi_lists_reset(void);

/* Test hooks: hold the current generation under the shared lock. Do not call
 * fdpi_decide() on the same thread while holding it (SRW locks are not
 * re-entrant); use fdpi_decide_in(). */
typedef struct fdpi_gen fdpi_gen;
const fdpi_gen *fdpi_lists_acquire(void);
void fdpi_lists_release(void);
enum fdpi_verdict fdpi_decide_in(const fdpi_gen *g, const char *host, size_t host_len,
                                 const uint32_t *dst_ip, int is_ipv6);
unsigned long fdpi_gen_number(const fdpi_gen *g);

/* Parses "a.b.c.d" or an IPv6 address, with optional "/prefix". Returns 1 and
 * fills is_v6, addr (network byte order; IPv4 in addr[0..3]) and prefix
 * (32/128 when absent). Exposed for tests. */
int fdpi_parse_cidr(const char *s, int *is_v6, uint8_t addr[16], int *prefix);

/* --fdpi-selftest-lists: loads the manifest, prints timings and memory, then
 * watches it and prints a timing line per reload until stdin closes or reads
 * "q". Never opens WinDivert. Returns a process exit code. */
int fdpi_lists_selftest(const char *manifest_path);

#endif
