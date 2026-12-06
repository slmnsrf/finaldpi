# FinalDPI modifications to GoodbyeDPI

This directory is a light fork of **GoodbyeDPI** by ValdikSS
(https://github.com/ValdikSS/GoodbyeDPI), licensed under the Apache License 2.0
(see `LICENSE`). Upstream `src/` and `LICENSE` were vendored verbatim from commit
`f593a276f9ec753889f80208c6a7c5cf455df94a` (2026-01-19); the first commit that adds
this directory is the unmodified upstream import, so `git diff <that commit> --
engine/goodbyedpi` shows every FinalDPI change.

As required by Apache-2.0 section 4(b), the upstream files changed by FinalDPI are
listed below. Files whose names start with `fdpi_`, the `tests/` directory, this
notice, `.gitignore` and `.gitattributes` are new FinalDPI files (MIT, FinalDPI
contributors).

## Modified upstream files

| File | Change |
|---|---|
| `Makefile` | WinDivert headers included with `-isystem` (third-party header, `-Wpedantic` noise); per-object warning suppressions for diagnostics GCC 16 reports in unmodified upstream code (`goodbyedpi.o`: `-Wno-overlength-strings -Wno-pointer-arith -Wno-stringop-overflow -Wno-stringop-overread`; `fakepackets.o`: `-Wno-sign-conversion`), so the FinalDPI build can require zero warnings. |
| `goodbyedpi.c` | Two `printf` format specifiers corrected to match their argument types (`%lu` for a `DWORD`, `%d` for an `int`). |

## New FinalDPI files

| File | Purpose |
|---|---|
| `.gitattributes`, `.gitignore` | Keep upstream files LF; ignore build outputs. |
| `NOTICE-FinalDPI.md` | This notice. |
| `fdpi_lists.c`, `fdpi_lists.h` | List generations (manifest -> `gen-<n>` directory), host/IP decision rule incl. whitelist and soft-exclude, live reload under an SRW lock, `--fdpi-selftest-lists`. |
| `tests/test_fdpi.c`, `tests/Makefile` | Unit tests for the fdpi_* modules (no admin, no WinDivert). |
