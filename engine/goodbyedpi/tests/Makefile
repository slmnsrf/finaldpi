# FinalDPI fork unit tests (MIT, FinalDPI contributors).
# Builds the fdpi_* modules with the same warning flags as the upstream Makefile and
# links them into test_fdpi.exe. Needs no WinDivert and no admin rights.
#   mingw32-make -C engine/goodbyedpi/tests && engine/goodbyedpi/tests/test_fdpi.exe

CC = gcc
CFLAGS = -std=c99 -pipe -O2 -D_FORTIFY_SOURCE=2 -fstack-protector \
         -Wall -Wextra -Wpedantic -Wformat=2 -Wformat-overflow=2 -Wformat-truncation=2 \
         -Wformat-security -Wno-format-nonliteral -Wshadow -Wstrict-aliasing=1 \
         -Wnull-dereference -Warray-bounds=2 -Wimplicit-fallthrough=3 \
         -Wstringop-overflow=4 \
         -Wformat-signedness -Wstrict-overflow=2 -Wcast-align=strict \
         -Wfloat-equal -Wcast-align -Wsign-conversion
LIBS = -lpsapi -l:libssp.a

MODULES = ../fdpi_lists.c ../fdpi_autoadd.c ../fdpi_packet.c
HEADERS = $(wildcard ../fdpi_*.h)

.PHONY: all clean test filtercheck

all: test_fdpi.exe

test_fdpi.exe: test_fdpi.c $(MODULES) $(HEADERS)
	$(CC) $(CFLAGS) test_fdpi.c $(MODULES) $(LIBS) -o $@

test: test_fdpi.exe
	./test_fdpi.exe

# Opt-in: compiles/evaluates the fdpi WinDivert filter strings with WinDivert.dll's
# user-mode helpers (no driver, no handle, no admin). Needs engine/windivert.
WINDIVERT = ../../windivert
filtercheck.exe: filtercheck.c $(HEADERS)
	$(CC) $(CFLAGS) -isystem $(WINDIVERT)/include filtercheck.c -o $@

filtercheck: filtercheck.exe
	./filtercheck.exe

clean:
	-rm -f test_fdpi.exe filtercheck.exe
