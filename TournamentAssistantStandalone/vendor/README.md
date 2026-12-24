# Vendored libraries

These are compiled straight into `libTAStandalone.so`, so the mod has no extra runtime dependency.

| Folder | Source | Revision | License |
|---|---|---|---|
| `reactive` | [reactive-platform/reactive-quest](https://github.com/reactive-platform/reactive-quest), the Quest port of [Reactive](https://reactiveui.beatleader.com/) | `743aba6` | MIT, see `reactive/LICENSE` |
| `yoga` | [facebook/yoga](https://github.com/facebook/yoga), the `yoga/` sources and `cmake/project-defaults.cmake` only | `042f501` (v3.2.1) | MIT, see `yoga/LICENSE` |
| `wslay` | [tatsuhiro-t/wslay](https://github.com/tatsuhiro-t/wslay), WebSocket framing for the connection to the TA server (`src/TA/WebSocket.cpp`); the `lib/` sources and `COPYING` only | `c9a84aa` (release-1.1.1) | MIT, see `wslay/COPYING` |

## Local modifications

- `wslay`: no source changes. `lib/includes/wslay/wslayver.h` is added, generated from upstream's `wslayver.h.in` with the version filled in (upstream's build makes it). Upstream's `config.h` isn't used; `CMakeLists.txt` defines `HAVE_ARPA_INET_H` and `HAVE_NETINET_IN_H` instead. It is built as the static lib `ta_wslay` with the mod's `-fvisibility=hidden`, so none of its symbols are exported from `libTAStandalone.so` and it can't clash with another mod's copy.
