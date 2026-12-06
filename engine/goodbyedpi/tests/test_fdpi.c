/*
 * FinalDPI fork unit tests (MIT, FinalDPI contributors).
 * Plain C, no admin rights, no WinDivert. Prints ALL PASS on success.
 */
#include <windows.h>
#include <psapi.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "../fdpi_lists.h"

static int failures = 0;
static int checks = 0;

#define CHECK(expr) do { \
    checks++; \
    if (!(expr)) { \
        failures++; \
        printf("  FAIL %s:%d: %s\n", __FILE__, __LINE__, #expr); \
    } \
} while (0)

/* ---------- helpers ---------- */

static char g_root[MAX_PATH];        /* per-run temp directory, trailing backslash */
static char g_manifest[MAX_PATH];
static char g_last_line[512];
static volatile LONG g_lines = 0;

static void capture_line(const char *line) {
    strncpy(g_last_line, line, sizeof(g_last_line) - 1);
    g_last_line[sizeof(g_last_line) - 1] = '\0';
    InterlockedIncrement(&g_lines);
}

static double now_ms(void) {
    LARGE_INTEGER f, c;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&c);
    return (double)c.QuadPart * 1000.0 / (double)f.QuadPart;
}

static size_t working_set(void) {
    PROCESS_MEMORY_COUNTERS pmc;
    memset(&pmc, 0, sizeof(pmc));
    GetProcessMemoryInfo(GetCurrentProcess(), &pmc, sizeof(pmc));
    return pmc.WorkingSetSize;
}

static void write_file(const char *path, const char *content) {
    FILE *f = fopen(path, "wb");
    if (!f) { printf("cannot write %s\n", path); exit(2); }
    fputs(content, f);
    fclose(f);
}

static void path_in_root(char *out, size_t outlen, const char *rel) {
    snprintf(out, outlen, "%s%s", g_root, rel);
}

/* Writes <root>/gen-<n>/{five files}. NULL content = empty file. */
static void make_gen(unsigned n, const char *hosts, const char *hexcl,
                     const char *ips, const char *iexcl, const char *isoft) {
    char dir[MAX_PATH], p[MAX_PATH], rel[64];
    snprintf(rel, sizeof(rel), "gen-%u", n);
    path_in_root(dir, sizeof(dir), rel);
    CreateDirectoryA(dir, NULL);
    snprintf(p, sizeof(p), "%s\\hosts.txt", dir);             write_file(p, hosts ? hosts : "");
    snprintf(p, sizeof(p), "%s\\hosts-exclude.txt", dir);     write_file(p, hexcl ? hexcl : "");
    snprintf(p, sizeof(p), "%s\\ips.txt", dir);               write_file(p, ips ? ips : "");
    snprintf(p, sizeof(p), "%s\\ips-exclude.txt", dir);       write_file(p, iexcl ? iexcl : "");
    snprintf(p, sizeof(p), "%s\\ips-soft-exclude.txt", dir);  write_file(p, isoft ? isoft : "");
}

/* Atomically points the manifest at name (temp file + rename, like the service). */
static void set_manifest_name(const char *name) {
    char tmp[MAX_PATH];
    snprintf(tmp, sizeof(tmp), "%s.tmp", g_manifest);
    write_file(tmp, name);
    if (!MoveFileExA(tmp, g_manifest, MOVEFILE_REPLACE_EXISTING)) {
        printf("rename failed: %lu\n", GetLastError());
        exit(2);
    }
}

static void set_manifest(unsigned n) {
    char name[32];
    snprintf(name, sizeof(name), "gen-%u\r\n", n);
    set_manifest_name(name);
}

static int load_gen(unsigned n, const char *hosts, const char *hexcl,
                    const char *ips, const char *iexcl, const char *isoft) {
    make_gen(n, hosts, hexcl, ips, iexcl, isoft);
    set_manifest(n);
    return fdpi_lists_load_manifest(g_manifest);
}

static uint32_t v4(unsigned a, unsigned b, unsigned c, unsigned d) {
    uint8_t bytes[4] = { (uint8_t)a, (uint8_t)b, (uint8_t)c, (uint8_t)d };
    uint32_t w;
    memcpy(&w, bytes, 4);   /* network byte order, as in an IP header */
    return w;
}

static void v6(const char *s, uint32_t out[4]) {
    uint8_t a[16];
    int is6 = 0, prefix = 0;
    if (!fdpi_parse_cidr(s, &is6, a, &prefix) || !is6) { printf("bad v6 %s\n", s); exit(2); }
    memcpy(out, a, 16);
}

static enum fdpi_verdict dh(const char *host) {
    return fdpi_decide(host, host ? strlen(host) : 0, NULL, 0);
}

static enum fdpi_verdict dh4(const char *host, uint32_t ip) {
    return fdpi_decide(host, host ? strlen(host) : 0, &ip, 0);
}

static enum fdpi_verdict dh6(const char *host, const char *ip) {
    uint32_t a[4];
    v6(ip, a);
    return fdpi_decide(host, host ? strlen(host) : 0, a, 1);
}

/* ---------- Task 4 tests ---------- */

static void test_parent_match(void) {
    CHECK(load_gen(1, "discord.com\n", NULL, NULL, NULL, NULL) == 1);
    CHECK(dh("cdn.discord.com") == FDPI_TOUCH);
    CHECK(dh("discord.com") == FDPI_TOUCH);
    CHECK(dh("notdiscord.com") == FDPI_SKIP);
    CHECK(dh("com") == FDPI_SKIP);
    CHECK(dh(NULL) == FDPI_SKIP);
}

static void test_exact_prefix(void) {
    CHECK(load_gen(2, "^discord.com\n", NULL, NULL, NULL, NULL) == 1);
    CHECK(dh("discord.com") == FDPI_TOUCH);
    CHECK(dh("a.discord.com") == FDPI_SKIP);
}

static void test_whitelist_wins(void) {
    CHECK(load_gen(3, "discord.com\n", "status.discord.com\n", NULL, NULL, NULL) == 1);
    CHECK(dh("status.discord.com") == FDPI_SKIP);
    CHECK(dh("x.status.discord.com") == FDPI_SKIP);
    CHECK(dh("discord.com") == FDPI_TOUCH);
    CHECK(dh("gateway.discord.com") == FDPI_TOUCH);
    CHECK(fdpi_host_is_listed_or_excluded("status.discord.com", 18) == 1);
    CHECK(fdpi_host_is_listed_or_excluded("a.discord.com", 13) == 1);
    CHECK(fdpi_host_is_listed_or_excluded("example.org", 11) == 0);
}

static void test_ip_list(void) {
    CHECK(load_gen(4, NULL, NULL, "162.159.128.0/19\n", NULL, NULL) == 1);
    CHECK(dh4(NULL, v4(162, 159, 130, 1)) == FDPI_TOUCH);
    CHECK(dh4(NULL, v4(162, 159, 128, 0)) == FDPI_TOUCH);
    CHECK(dh4(NULL, v4(162, 159, 159, 255)) == FDPI_TOUCH);
    CHECK(dh4(NULL, v4(162, 159, 160, 0)) == FDPI_SKIP);
    CHECK(dh4(NULL, v4(162, 159, 127, 255)) == FDPI_SKIP);
    CHECK(dh4("unlisted.example", v4(162, 159, 130, 1)) == FDPI_TOUCH);
    CHECK(load_gen(5, NULL, NULL, "162.159.128.0/19\n", "162.159.130.0/24\n", NULL) == 1);
    CHECK(dh4(NULL, v4(162, 159, 130, 1)) == FDPI_SKIP);
    CHECK(dh4(NULL, v4(162, 159, 131, 1)) == FDPI_TOUCH);
}

static void test_ipv6_cidr(void) {
    CHECK(load_gen(6, NULL, NULL, "2606:4700::/32\n2001:db8::1\n", NULL, NULL) == 1);
    CHECK(dh6(NULL, "2606:4700:10::6816:1") == FDPI_TOUCH);
    CHECK(dh6(NULL, "2606:4701::1") == FDPI_SKIP);
    CHECK(dh6(NULL, "2001:db8::1") == FDPI_TOUCH);
    CHECK(dh6(NULL, "2001:db8::2") == FDPI_SKIP);
    /* An IPv4 address must not match IPv6 ranges and vice versa. */
    CHECK(dh4(NULL, v4(38, 6, 71, 0)) == FDPI_SKIP);
}

static void test_case_and_trailing_dot(void) {
    CHECK(load_gen(7, "Discord.COM.\n", NULL, NULL, NULL, NULL) == 1);
    CHECK(dh("DISCORD.COM.") == FDPI_TOUCH);
    CHECK(dh("Cdn.Discord.Com") == FDPI_TOUCH);
}

static void test_list_file_syntax(void) {
    /* Comments, blank lines, CRLF, surrounding whitespace, duplicates. */
    CHECK(load_gen(8, "# header\r\n\r\n  roblox.com  \r\nroblox.com\r\nrbxcdn.com # cdn\r\n",
                   NULL, "  # c\r\n1.2.3.4\r\n", NULL, NULL) == 1);
    CHECK(dh("www.roblox.com") == FDPI_TOUCH);
    CHECK(dh("x.rbxcdn.com") == FDPI_TOUCH);
    CHECK(dh4(NULL, v4(1, 2, 3, 4)) == FDPI_TOUCH);
    struct fdpi_load_stats st;
    fdpi_lists_last_stats(&st);
    CHECK(st.generation == 8);
    CHECK(st.hosts == 2);
    CHECK(st.ips == 1);
}

static void test_ack_line(void) {
    g_last_line[0] = '\0';
    CHECK(load_gen(9, "a.com\nb.com\n^c.com\n", "x.a.com\n", "1.1.1.1\n10.0.0.0/8\n", NULL, NULL) == 1);
    CHECK(strcmp(g_last_line, "lists loaded: generation 9, 3 hosts, 2 ips") == 0);
    if (strcmp(g_last_line, "lists loaded: generation 9, 3 hosts, 2 ips") != 0)
        printf("  got: '%s'\n", g_last_line);
}

static void test_ips_exclude_beats_hosts(void) {
    CHECK(load_gen(10, "discord.com\n", NULL, NULL, "1.2.3.4\n2001:db8::/64\n", NULL) == 1);
    CHECK(dh4("discord.com", v4(1, 2, 3, 4)) == FDPI_SKIP);
    CHECK(dh6("discord.com", "2001:db8::5") == FDPI_SKIP);
    CHECK(dh4("discord.com", v4(1, 2, 3, 5)) == FDPI_TOUCH);
}

/* A4: an included IP shared with a whitelisted host must not be touched when the
 * host name can't be read. */
static void test_soft_exclude_v4(void) {
    CHECK(load_gen(11, "discord.com\n", "status.discord.com\n",
                   "104.16.0.0/16\n", NULL, "104.16.5.5\n104.16.7.0/24\n") == 1);
    CHECK(dh4(NULL, v4(104, 16, 5, 5)) == FDPI_SKIP);
    CHECK(dh4(NULL, v4(104, 16, 7, 99)) == FDPI_SKIP);
    CHECK(dh4(NULL, v4(104, 16, 9, 9)) == FDPI_TOUCH);
    /* Host readable and not whitelisted: the soft exclusion does not apply. */
    CHECK(dh4("other.example", v4(104, 16, 5, 5)) == FDPI_TOUCH);
    /* Host readable and whitelisted: never touched. */
    CHECK(dh4("status.discord.com", v4(104, 16, 9, 9)) == FDPI_SKIP);
    CHECK(fdpi_ip_is_excluded((uint32_t[]){ v4(104, 16, 5, 5) }, 0) == 1);
    CHECK(fdpi_ip_is_excluded((uint32_t[]){ v4(104, 16, 9, 9) }, 0) == 0);
}

static void test_soft_exclude_v6(void) {
    CHECK(load_gen(12, NULL, "status.discord.com\n",
                   "2606:4700::/32\n", NULL, "2606:4700::6810:1\n2606:4700:aa::/48\n") == 1);
    CHECK(dh6(NULL, "2606:4700::6810:1") == FDPI_SKIP);
    CHECK(dh6(NULL, "2606:4700:aa:1::1") == FDPI_SKIP);
    CHECK(dh6(NULL, "2606:4700::6810:2") == FDPI_TOUCH);
    CHECK(dh6("status.discord.com", "2606:4700::6810:2") == FDPI_SKIP);
}

/* A4: exclusions are exact ("^name") or cover subdomains (parent). */
static void test_soft_exclude_exact_and_parent(void) {
    CHECK(load_gen(13, NULL, "^exact.example\nparent.example\n",
                   "203.0.113.0/24\n", NULL, "203.0.113.10\n") == 1);
    CHECK(dh4("exact.example", v4(203, 0, 113, 1)) == FDPI_SKIP);
    CHECK(dh4("sub.exact.example", v4(203, 0, 113, 1)) == FDPI_TOUCH);
    CHECK(dh4("parent.example", v4(203, 0, 113, 1)) == FDPI_SKIP);
    CHECK(dh4("deep.child.parent.example", v4(203, 0, 113, 1)) == FDPI_SKIP);
    CHECK(dh4(NULL, v4(203, 0, 113, 10)) == FDPI_SKIP);
    CHECK(dh4(NULL, v4(203, 0, 113, 11)) == FDPI_TOUCH);
}

static void test_reload_swaps_atomically(void) {
    CHECK(load_gen(20, "a.com\n", NULL, NULL, NULL, NULL) == 1);
    CHECK(dh("a.com") == FDPI_TOUCH);
    CHECK(dh("b.com") == FDPI_SKIP);
    CHECK(load_gen(21, "b.com\n", "a.com\n", NULL, NULL, NULL) == 1);
    CHECK(dh("a.com") == FDPI_SKIP);
    CHECK(dh("b.com") == FDPI_TOUCH);
    CHECK(fdpi_lists_generation() == 21);
}

static void test_bad_generation_keeps_old(void) {
    CHECK(load_gen(22, "keep.com\n", NULL, NULL, NULL, NULL) == 1);
    set_manifest(99);                                   /* no such directory */
    CHECK(fdpi_lists_load_manifest(g_manifest) == 0);
    CHECK(fdpi_lists_generation() == 22);
    CHECK(dh("keep.com") == FDPI_TOUCH);
    CHECK(strncmp(g_last_line, "lists error:", 12) == 0);
}

static void test_bad_manifest_names(void) {
    CHECK(load_gen(23, "keep.com\n", NULL, NULL, NULL, NULL) == 1);
    set_manifest_name("..\\gen-23");
    CHECK(fdpi_lists_load_manifest(g_manifest) == 0);
    set_manifest_name("");
    CHECK(fdpi_lists_load_manifest(g_manifest) == 0);
    set_manifest_name("gen-");
    CHECK(fdpi_lists_load_manifest(g_manifest) == 0);
    CHECK(fdpi_lists_load_manifest("Z:\\definitely\\missing\\current") == 0);
    CHECK(fdpi_lists_generation() == 23);
}

static void test_missing_file_fails(void) {
    char p[MAX_PATH];
    CHECK(load_gen(24, "keep.com\n", NULL, NULL, NULL, NULL) == 1);
    make_gen(25, "new.com\n", NULL, NULL, NULL, NULL);
    path_in_root(p, sizeof(p), "gen-25\\ips-soft-exclude.txt");
    DeleteFileA(p);
    set_manifest(25);
    CHECK(fdpi_lists_load_manifest(g_manifest) == 0);
    CHECK(fdpi_lists_generation() == 24);
}

/* A bad line in an include list is skipped (fewer touches is safe); a bad line in
 * an exclude list fails the whole generation (a lost exclusion is not safe). */
static void test_bad_lines(void) {
    struct fdpi_load_stats st;
    CHECK(load_gen(26, "good.com\nbad host.com\nbad/slash.com\n", NULL,
                   "1.2.3.4\n300.1.1.1\n0.0.0.0/0\n::/0\n", NULL, NULL) == 1);
    fdpi_lists_last_stats(&st);
    CHECK(st.hosts == 1);
    CHECK(st.ips == 1);
    CHECK(st.skipped_lines == 5);
    CHECK(dh4(NULL, v4(9, 9, 9, 9)) == FDPI_SKIP);      /* 0.0.0.0/0 was not taken */
    CHECK(load_gen(27, "good.com\n", "bad host.com\n", NULL, NULL, NULL) == 0);
    CHECK(load_gen(28, "good.com\n", NULL, NULL, "1.2.3\n", NULL) == 0);
    CHECK(load_gen(29, "good.com\n", NULL, NULL, NULL, "zzz\n") == 0);
    CHECK(fdpi_lists_generation() == 26);
}

static void test_parse_cidr(void) {
    uint8_t a[16];
    int is6 = -1, pfx = -1;
    CHECK(fdpi_parse_cidr("10.1.2.3/8", &is6, a, &pfx) == 1 && !is6 && pfx == 8 && a[0] == 10 && a[3] == 3);
    CHECK(fdpi_parse_cidr("1.2.3.4", &is6, a, &pfx) == 1 && pfx == 32);
    CHECK(fdpi_parse_cidr("::1", &is6, a, &pfx) == 1 && is6 && pfx == 128 && a[15] == 1 && a[0] == 0);
    CHECK(fdpi_parse_cidr("2001:db8::/32", &is6, a, &pfx) == 1 && a[0] == 0x20 && a[1] == 0x01 && a[3] == 0xb8);
    CHECK(fdpi_parse_cidr("::ffff:1.2.3.4", &is6, a, &pfx) == 1 && is6 && a[10] == 0xff && a[12] == 1 && a[15] == 4);
    CHECK(fdpi_parse_cidr("1:2:3:4:5:6:7:8", &is6, a, &pfx) == 1 && a[14] == 0 && a[15] == 8);
    CHECK(fdpi_parse_cidr("1.2.3.4/33", &is6, a, &pfx) == 0);
    CHECK(fdpi_parse_cidr("1.2.3.256", &is6, a, &pfx) == 0);
    CHECK(fdpi_parse_cidr("1.2.3.4.5", &is6, a, &pfx) == 0);
    CHECK(fdpi_parse_cidr("1::2::3", &is6, a, &pfx) == 0);
    CHECK(fdpi_parse_cidr("1:2:3:4:5:6:7:8:9", &is6, a, &pfx) == 0);
    CHECK(fdpi_parse_cidr("::/129", &is6, a, &pfx) == 0);
    CHECK(fdpi_parse_cidr("12345::", &is6, a, &pfx) == 0);
    CHECK(fdpi_parse_cidr("", &is6, a, &pfx) == 0);
}

/* ---------- A15: reader safety and watcher ---------- */

static HANDLE g_reader_ready, g_reader_go;
static volatile LONG g_reloads_done = 0;
static volatile LONG g_reader_ok = 0;

static DWORD WINAPI reader_thread(LPVOID arg) {
    (void)arg;
    const fdpi_gen *g = fdpi_lists_acquire();
    int ok = g && fdpi_gen_number(g) == 30 &&
             fdpi_decide_in(g, "held.com", 8, NULL, 0) == FDPI_TOUCH;
    SetEvent(g_reader_ready);
    WaitForSingleObject(g_reader_go, INFINITE);
    /* Two reloads were requested meanwhile; our generation must still be intact. */
    ok = ok && fdpi_gen_number(g) == 30 &&
         fdpi_decide_in(g, "held.com", 8, NULL, 0) == FDPI_TOUCH &&
         fdpi_decide_in(g, "third.com", 9, NULL, 0) == FDPI_SKIP;
    InterlockedExchange(&g_reader_ok, ok);
    fdpi_lists_release();
    return 0;
}

static DWORD WINAPI reloader_thread(LPVOID arg) {
    (void)arg;
    set_manifest(31);
    fdpi_lists_load_manifest(g_manifest);
    set_manifest(32);
    fdpi_lists_load_manifest(g_manifest);
    InterlockedExchange(&g_reloads_done, 1);
    return 0;
}

static void test_reader_held_across_two_reloads(void) {
    CHECK(load_gen(30, "held.com\n", NULL, NULL, NULL, NULL) == 1);
    make_gen(31, "second.com\n", NULL, NULL, NULL, NULL);
    make_gen(32, "third.com\n", "held.com\n", NULL, NULL, NULL);
    g_reader_ready = CreateEventA(NULL, TRUE, FALSE, NULL);
    g_reader_go = CreateEventA(NULL, TRUE, FALSE, NULL);
    HANDLE r = CreateThread(NULL, 0, reader_thread, NULL, 0, NULL);
    WaitForSingleObject(g_reader_ready, INFINITE);
    HANDLE l = CreateThread(NULL, 0, reloader_thread, NULL, 0, NULL);
    Sleep(300);
    /* The swap needs the exclusive lock, so neither reload can finish yet. */
    CHECK(InterlockedCompareExchange(&g_reloads_done, 0, 0) == 0);
    SetEvent(g_reader_go);
    WaitForSingleObject(r, 5000);
    WaitForSingleObject(l, 5000);
    CHECK(g_reader_ok == 1);
    CHECK(g_reloads_done == 1);
    CHECK(fdpi_lists_generation() == 32);
    CHECK(dh("held.com") == FDPI_SKIP);
    CHECK(dh("third.com") == FDPI_TOUCH);
    CloseHandle(r); CloseHandle(l);
    CloseHandle(g_reader_ready); CloseHandle(g_reader_go);
}

static int wait_generation(unsigned long want, double timeout_ms, double *took) {
    double t0 = now_ms();
    while (now_ms() - t0 < timeout_ms) {
        if (fdpi_lists_generation() == want) {
            if (took) *took = now_ms() - t0;
            return 1;
        }
        Sleep(5);
    }
    return 0;
}

static void test_watcher_picks_up_edit(void) {
    double took = 0;
    CHECK(load_gen(40, "w.com\n", NULL, NULL, NULL, NULL) == 1);
    fdpi_lists_set_poll_ms(250);
    CHECK(fdpi_lists_start_watcher(g_manifest) == 1);
    make_gen(41, "w2.com\n", NULL, NULL, NULL, NULL);
    set_manifest(41);
    CHECK(wait_generation(41, 2000, &took) == 1);
    printf("  watcher: small edit -> applied in %.0f ms\n", took);
    CHECK(took < 1000);
    CHECK(dh("w2.com") == FDPI_TOUCH);
    fdpi_lists_stop_watcher();
}

/* A15: rapid edits whose manifest contents have the same length. */
static void test_rapid_same_length_manifest(void) {
    unsigned n;
    CHECK(load_gen(50, "r50.com\n", NULL, NULL, NULL, NULL) == 1);
    for (n = 51; n <= 59; n++) {
        char h[32];
        snprintf(h, sizeof(h), "r%u.com\n", n);
        make_gen(n, h, NULL, NULL, NULL, NULL);
    }
    fdpi_lists_set_poll_ms(20);
    CHECK(fdpi_lists_start_watcher(g_manifest) == 1);
    for (n = 51; n <= 59; n++)
        set_manifest(n);                 /* no pause: several land within one poll */
    CHECK(wait_generation(59, 3000, NULL) == 1);
    CHECK(dh("r59.com") == FDPI_TOUCH);
    CHECK(dh("r58.com") == FDPI_SKIP);
    /* Two more back to back, then nothing: the last one must win. */
    make_gen(60, "r60.com\n", NULL, NULL, NULL, NULL);
    make_gen(61, "r61.com\n", NULL, NULL, NULL, NULL);
    set_manifest(60);
    set_manifest(61);
    CHECK(wait_generation(61, 3000, NULL) == 1);
    Sleep(200);
    CHECK(fdpi_lists_generation() == 61);
    fdpi_lists_stop_watcher();
    fdpi_lists_set_poll_ms(250);
}

/* ---------- size: ~450k hosts (OISD NSFW scale) ---------- */

static void write_large_hosts(const char *path, unsigned count, unsigned seed) {
    FILE *f = fopen(path, "wb");
    static const char *tlds[] = { "com", "net", "org", "xyz", "co.uk", "com.tr", "info", "tv" };
    unsigned x = seed;
    char name[64];
    if (!f) exit(2);
    for (unsigned i = 0; i < count; i++) {
        unsigned len = 6 + (x % 13), j;
        for (j = 0; j < len; j++) {
            x = x * 1103515245u + 12345u;
            name[j] = (char)('a' + (x >> 16) % 26);
        }
        name[len] = '\0';
        x = x * 1103515245u + 12345u;
        fprintf(f, "%s%u.%s\n", name, i % 1000, tlds[(x >> 16) % 8]);
    }
    fclose(f);
}

static void test_reload_large(void) {
    char p[MAX_PATH];
    double t0, t1;
    struct fdpi_load_stats st;
    fdpi_lists_reset();
    make_gen(70, NULL, "status.discord.com\n", "162.159.128.0/19\n", NULL, NULL);
    path_in_root(p, sizeof(p), "gen-70\\hosts.txt");
    write_large_hosts(p, 450000, 1);
    make_gen(71, NULL, "status.discord.com\nmy-exception.com\n", "162.159.128.0/19\n", NULL, NULL);
    path_in_root(p, sizeof(p), "gen-71\\hosts.txt");
    write_large_hosts(p, 450001, 1);

    size_t ws0 = working_set();
    set_manifest(70);
    t0 = now_ms();
    CHECK(fdpi_lists_load_manifest(g_manifest) == 1);
    t1 = now_ms();
    size_t ws1 = working_set();
    fdpi_lists_last_stats(&st);
    double mb = (double)(ws1 > ws0 ? ws1 - ws0 : 0) / (1024.0 * 1024.0);
    printf("  large: %zu hosts loaded in %.0f ms (build %.0f, swap %.1f), working set +%.1f MB\n",
           st.hosts, t1 - t0, st.build_ms, st.swap_ms, mb);
    CHECK(st.hosts >= 449000);
    CHECK(t1 - t0 < 2000);
    CHECK(mb < 60.0);

    /* Reload (adult list on + one edit) and check the old generation was freed. */
    set_manifest(71);
    t0 = now_ms();
    CHECK(fdpi_lists_load_manifest(g_manifest) == 1);
    t1 = now_ms();
    size_t ws2 = working_set();
    double mb2 = (double)(ws2 > ws0 ? ws2 - ws0 : 0) / (1024.0 * 1024.0);
    printf("  large: reload in %.0f ms, working set after reload +%.1f MB\n", t1 - t0, mb2);
    CHECK(t1 - t0 < 2000);
    CHECK(mb2 < 60.0);
    CHECK(dh("my-exception.com") == FDPI_SKIP);
    CHECK(dh4(NULL, v4(162, 159, 130, 1)) == FDPI_TOUCH);

    /* Lookup cost with the large table. */
    t0 = now_ms();
    for (int i = 0; i < 200000; i++)
        (void)dh("a.very.deep.subdomain.of.some-unlisted-site.example.com");
    t1 = now_ms();
    printf("  large: %.2f us per lookup (8 labels, miss)\n", (t1 - t0) * 1000.0 / 200000.0);
}

/* ---------- runner ---------- */

static void setup_root(void) {
    char tmp[MAX_PATH];
    GetTempPathA(sizeof(tmp), tmp);
    snprintf(g_root, sizeof(g_root), "%sfdpi-tests-%lu\\", tmp, GetCurrentProcessId());
    CreateDirectoryA(g_root, NULL);
    snprintf(g_manifest, sizeof(g_manifest), "%scurrent", g_root);
}

static void cleanup_root(void) {
    char cmd[MAX_PATH + 32];
    snprintf(cmd, sizeof(cmd), "rmdir /s /q \"%s\" >nul 2>&1", g_root);
    system(cmd);
}

#define RUN(t) do { int f0 = failures; t(); printf("%s %s\n", failures == f0 ? "ok  " : "FAIL", #t); } while (0)

int main(void) {
    setvbuf(stdout, NULL, _IONBF, 0);
    setup_root();
    fdpi_lists_set_output(capture_line);

    RUN(test_parse_cidr);
    RUN(test_parent_match);
    RUN(test_exact_prefix);
    RUN(test_whitelist_wins);
    RUN(test_ip_list);
    RUN(test_ipv6_cidr);
    RUN(test_case_and_trailing_dot);
    RUN(test_list_file_syntax);
    RUN(test_ack_line);
    RUN(test_ips_exclude_beats_hosts);
    RUN(test_soft_exclude_v4);
    RUN(test_soft_exclude_v6);
    RUN(test_soft_exclude_exact_and_parent);
    RUN(test_reload_swaps_atomically);
    RUN(test_bad_generation_keeps_old);
    RUN(test_bad_manifest_names);
    RUN(test_missing_file_fails);
    RUN(test_bad_lines);
    RUN(test_reader_held_across_two_reloads);
    RUN(test_watcher_picks_up_edit);
    RUN(test_rapid_same_length_manifest);
    RUN(test_reload_large);

    fdpi_lists_reset();
    cleanup_root();
    printf("%d checks, %d failed\n", checks, failures);
    if (failures) {
        printf("FAILED\n");
        return 1;
    }
    printf("ALL PASS\n");
    return 0;
}
