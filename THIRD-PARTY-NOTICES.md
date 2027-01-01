# Third-party notices

The package `Pageside.Engine` has files with JavaScriptCore and what it needs, in `runtimes/*/native`. [`tools/webkit/build.sh`](tools/webkit/build.sh)
links them of what others have compiled, and says exactly which versions. The source is not changed.

| What | License | Source |
| --- | --- | --- |
| JavaScriptCore, WTF and bmalloc from WebKit, with changes by Bun | LGPL 2 or later for some files, and BSD with 2 clauses for the others | [oven-sh/WebKit](https://github.com/oven-sh/WebKit) |
| ICU, with data from Unicode CLDR | Unicode License V3 | [unicode-org/icu](https://github.com/unicode-org/icu) |
| mimalloc | MIT, Copyright Microsoft Corporation, Daan Leijen | [microsoft/mimalloc](https://github.com/microsoft/mimalloc) |
| Zstandard, to read what Bun has compressed in ICU | BSD with 3 clauses, Copyright Meta Platforms, Inc. | [facebook/zstd](https://github.com/facebook/zstd) |
| libstdc++ and libgcc | GPL 3 with the GCC Runtime Library Exception | [gcc.gnu.org](https://gcc.gnu.org) |

JavaScriptCore is in a file of its own, and you may replace it with one that you have changed: `PAGESIDE_JAVASCRIPTCORE` is the path to it.

WebKit has code from more people than these. Their notices are in the files in [WebKit's source](https://github.com/oven-sh/WebKit), and these are the
licenses of the largest parts:

- WebKit: [LICENSE-LGPL-2](https://github.com/oven-sh/WebKit/blob/main/Source/WebCore/LICENSE-LGPL-2) and
  [LICENSE-APPLE](https://github.com/oven-sh/WebKit/blob/main/Source/WebCore/LICENSE-APPLE)
- ICU: [LICENSE](https://github.com/unicode-org/icu/blob/main/LICENSE)
- mimalloc: [LICENSE](https://github.com/microsoft/mimalloc/blob/main/LICENSE)
- Zstandard: [LICENSE](https://github.com/facebook/zstd/blob/dev/LICENSE)
