#!/bin/bash
# Makes libJavaScriptCore.so for Pageside.Engine, out of what Bun has compiled of WebKit. Nothing of WebKit is compiled here.
#
#   tools/webkit/build.sh linux-x64                   On Ubuntu 22.04 or newer. That system's glibc is the oldest that the file works with.
#   tools/webkit/build.sh linux-musl-x64 <folder>     The folder has the files of an Alpine system with build-base, since LLVM doesn't run there.
#                                                     docker export $(docker create mcr.microsoft.com/dotnet/sdk:10.0-alpine-aot-amd64) | tar x -C <folder>
#
# The file ends up in artifacts/webkit/<system>, where Pageside.Engine.csproj finds it. It takes ten minutes, and 4 GB in artifacts/webkit-build.
# Set WORK to have that somewhere else.
#
# Bun's libraries are made to be put in a program, and machine code for a program can't be put in a library that is loaded later. So this takes
# the ones that LLVM hasn't made machine code of yet, says in them that they are for a library, and lets LLVM do the rest.
set -euo pipefail

# A newer one is at https://github.com/oven-sh/WebKit/releases. The checksums are for these files, so change them too.
# LLVM has to be as new as what Bun used. The first lines of llvm-dis say which that is.
webkit=autobuild-862c6c58de1b43ebc778193f712bb3ca22456f46
llvm=23.1.8
mimalloc=3.2.8
zstd=1.5.7

system=${1:?Say which system, such as linux-x64.}
here=$(cd "$(dirname "$0")" && pwd)
to=$here/../../artifacts/webkit/$system
work=${WORK:-$here/../../artifacts/webkit-build}
case $system in
  linux-x64) bun=linux-amd64-lto sum=f4c1f2194cf28cae9c1ea6735ecbde76f15e4c800b6eac7247639e9b129c0922
    target=(--target=x86_64-unknown-linux-gnu) model=initial-exec ;;
  linux-musl-x64) bun=linux-amd64-musl-lto sum=aba0d6bf1ef6700ba0147de67feb6f17214bee6d0aeb86347fc97545018d2fa9
    target=(--target=x86_64-alpine-linux-musl "--sysroot=$(realpath "${2:?Say where the files of an Alpine system are.}")") model=global-dynamic ;;
  *) echo "There is nothing for $system yet." >&2; exit 1 ;;
esac

# get <folder> <sha256> <address> <more for tar>: unpacks it there, unless it is there already.
get() {
  [ -e "$1/.done" ] && return
  echo "Getting $3"
  rm -rf "$1" && mkdir -p "$1"
  curl -fsSL --retry 3 -o "$1.download" "$3"
  echo "$2  $1.download" | sha256sum -c --quiet
  tar xf "$1.download" --strip-components=1 -C "$1" "${@:4}"
  rm "$1.download"
  touch "$1/.done"
}

mkdir -p "$work" "$to"
cd "$work" && work=$PWD
get llvm 086f7f95f2273575072ad9adaabb5336eaa81ea3a9636543c08ef956de4e3d9e \
  "https://github.com/llvm/llvm-project/releases/download/llvmorg-$llvm/LLVM-$llvm-Linux-X64.tar.xz" \
  --wildcards "*/bin/"{clang,clang++,clang-23,lld,ld.lld,opt,llvm-ar,llvm-dis} "*/lib/clang/*"
get "$bun" "$sum" "https://github.com/oven-sh/WebKit/releases/download/$webkit/bun-webkit-$bun.tar.gz"
get mimalloc 68163666575518c213a6593850099adce3863b340ca2751103dbd1f253664e05 "https://github.com/microsoft/mimalloc/archive/refs/tags/v$mimalloc.tar.gz"
get zstd eb33e51f49a15e023950cd7825ca74a4a2b43db8354825ac24fc1b7ee09e6fa3 "https://github.com/facebook/zstd/releases/download/v$zstd/zstd-$zstd.tar.gz"
[ -e zstd/build/single_file_libs/zstddeclib.c ] || (cd zstd/build/single_file_libs && bash ./create_single_file_decoder.sh > /dev/null)
export PATH=$PWD/llvm/bin:$PATH

# Variables that each thread has of its own can't be found in a library as in a program. With glibc there is a way that is nearly as fast, if a
# library doesn't have many. LLVM only thinks of that for variables that other files don't see if they are hidden, and not internal.
export tls=
[ "$model" = initial-exec ] && tls='(initialexec)'
for_library() {
  file -b "$1" | grep -q bitcode || return 0
  llvm-dis -o - "$1" | sed -E -e 's/!"PIE Level", i32 2/!"PIE Level", i32 0/' -e "s/^(@[^ ]* = .*)thread_local /\\1thread_local$tls /" -e 's/^(@[^ ]* = )internal (thread_local)/\1hidden \2/' |
    opt -module-hash -module-summary -passes=verify -o "$1.new" - && mv "$1.new" "$1"
}
export -f for_library
parts=$system-parts
if [ ! -e "$parts/.done" ]; then
  echo "Making the parts ready for a library"
  rm -rf "$parts"
  for name in JavaScriptCore WTF bmalloc icui18n icuuc; do
    mkdir -p "$parts/$name"
    (cd "$parts/$name" && llvm-ar x "$work/$bun/lib/lib$name.a")
  done
  find "$parts" -name '*.*o' -print0 | xargs -0 -P "$(nproc)" -I{} bash -c 'for_library "$1"' _ {}
  touch "$parts/.done"
fi

echo "Linking"
c=(clang "${target[@]}" -O2 -fPIC -fvisibility=hidden -ffunction-sections -fdata-sections "-ftls-model=$model" -march=nehalem -w)
# A name in hooks.c has a number of its own in each version.
list=$(sed -n 's/.*AOT_NAMESPACE_OF_ENGINE_LIST \(EngineList_\([0-9a-f]*\)\).*/27\1/p' "$bun/include/JavaScriptCore/AOTBuiltinIDs.h")
"${c[@]}" -Imimalloc/include -Izstd/build/single_file_libs "-DENGINE_LIST=$list" -c "$here/hooks.c" -o "$parts/hooks.o"
"${c[@]}" $([[ $system == *musl* ]] && echo -DMI_LIBC_MUSL=1) -DNDEBUG -DMI_STATIC_LIB -Imimalloc/include -c mimalloc/src/static.c -o "$parts/mimalloc.o"

# What the API has. Everything else that it doesn't need is left out.
api=$(cat "$bun"/include/JavaScriptCore/JS{Base,BasePrivate,ContextRef,ContextRefPrivate,ObjectRef,ObjectRefPrivate,StringRef,ValueRef,TypedArray}.h |
  grep -oE '\bJS[A-Z][A-Za-z0-9]+\(' | tr -d '(' | sort -u | sed 's/^/-Wl,-u,/')
clang++ "${target[@]}" -fuse-ld=lld -shared -o "$to/libJavaScriptCore.so" "$parts/hooks.o" "$parts/mimalloc.o" \
  $(for name in JavaScriptCore WTF bmalloc icui18n icuuc; do echo "-Wl,--start-lib $parts/$name/*.*o -Wl,--end-lib"; done) $api \
  "$bun/lib/libicudata.a" -static-libstdc++ -static-libgcc -lpthread -ldl -lm \
  "-Wl,--version-script=$here/exports.map" -Wl,--gc-sections -Wl,--icf=safe -Wl,-Bsymbolic -Wl,-z,relro,-z,now,-z,noexecstack,-z,defs -Wl,-s \
  "-Wl,--thinlto-cache-dir=$system-cache" -Wl,-soname,libJavaScriptCore.so 2> >(grep -v 'loop not vectorized' >&2)
ls -l "$to/libJavaScriptCore.so"
