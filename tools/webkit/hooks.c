// What JavaScriptCore, as Bun builds it, needs from the program around it.
#include <mimalloc.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#define ZSTD_STATIC_LINKING_ONLY
#include "zstddeclib.c"

// Bun can take out parts of the engine from its programs. Nothing is taken out here.
const struct { _Alignas(8) uint8_t bytes[536]; } Bun__removableFeatureState = { { 0 } };
const char* Bun__removableFeatureName(uint16_t feature) { return ""; }
_Noreturn void Bun__abortForRemovedFeature(uint16_t feature) { abort(); }
int64_t Bun__throwForRemovedFeature(void* realm, uint16_t feature) { abort(); }
int64_t Bun__throwForRemovedBuiltin(void* realm, uint16_t feature, uint32_t builtin) { abort(); }
int64_t Bun__throwForRemovedFunction(void* realm, uint16_t feature, void* name) { abort(); }
void Bun__didFinishFirstCollectionOfCompiledProgram(void) { }
void Bun__outOfMemory(void) { abort(); }

// What the engine knows of its own functions when it compiles programs to files, which only Bun does. Bun makes these when it is built.
#define TABLE(name) const uint64_t table_##name[8192] __asm__("_ZN3JSC3AOT" #name "E") = { 0 };
TABLE(16builtinTableData) TABLE(23builtinTableFeatureUses) TABLE(25builtinTableMemberClasses) TABLE(27builtinTableCalledFunctions) TABLE(31builtinTableClassesByMemberName)
#define LIST_(list, name) TABLE_(list##name)
#define TABLE_(name) TABLE(name)
#define LIST(list, name) LIST_(list, name)
LIST(ENGINE_LIST, 22builtinTableNamedNames) LIST(ENGINE_LIST, 24builtinTableNamedClasses) LIST(ENGINE_LIST, 25builtinTableNamedBuiltins)

// Only for WebAssembly, which is off.
void Bun__initializeSHA1(void* context) { abort(); }
void Bun__updateSHA1(void* context, const uint8_t* bytes, size_t length) { abort(); }
void Bun__finishSHA1(void* context, uint8_t* digest) { abort(); }

#ifdef __GLIBC__
// The newest versions of these are only in glibc 2.38. The old ones do the same.
extern double oldMod(double, double);
__asm__(".symver oldMod, fmod@GLIBC_2.2.5");
double fmod(double a, double b) { return oldMod(a, b); }
extern unsigned long oldToNumber(const char*, char**, int);
__asm__(".symver oldToNumber, strtoul@GLIBC_2.2.5");
unsigned long __isoc23_strtoul(const char* text, char** end, int base) { return oldToNumber(text, end, base); }
#endif

// Only in Bun's own mimalloc.
void mi_on_thread_idle(void) { }

// Some of what ICU knows is compressed: the names of languages, currencies and so on. ICU asks here before it reads a part. A part is kept.
extern const unsigned char bun_icu_zstd_dict[];
extern const unsigned int bun_icu_zstd_dict_size;
static struct Part { const void* from; void* data; int32_t size; struct Part* next; }* s_parts[256];
static char s_lock;

const void* bun_icu_maybe_decompress(const void* from, int32_t* length)
{
    if (!from || memcmp(from, "\x28\xB5\x2F\xFD", 4)) return from;
    struct Part** first = &s_parts[((uintptr_t)from >> 4) % 256];
    const void* result = from;
    while (__atomic_test_and_set(&s_lock, __ATOMIC_ACQUIRE)) { }
    struct Part* part = *first;
    while (part && part->from != from) part = part->next;
    if (!part) {
        // The last part has no length.
        size_t packed = ZSTD_findFrameCompressedSize(from, *length > 0 ? (size_t)*length : (size_t)1 << 24);
        unsigned long long size = ZSTD_getFrameContentSize(from, 18);
        if (!ZSTD_isError(packed) && size < (1 << 28)) {
            ZSTD_DCtx* context = ZSTD_createDCtx();
            void* data = mi_malloc_aligned(size, 16);
            if (!ZSTD_isError(ZSTD_decompress_usingDict(context, data, size, from, packed, bun_icu_zstd_dict, bun_icu_zstd_dict_size))) {
                part = mi_malloc(sizeof *part);
                *part = (struct Part) { from, data, (int32_t)size, *first };
                *first = part;
            } else mi_free(data);
            ZSTD_freeDCtx(context);
        }
    }
    if (part) { *length = part->size; result = part->data; }
    __atomic_clear(&s_lock, __ATOMIC_RELEASE);
    return result;
}
