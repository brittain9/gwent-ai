/* Prints gw_abi_version() of the engine library named in argv[1]. The library is x86_64, as the Mono
   workers that load it under Rosetta are, so an arm64 Python cannot open it; scripts/local_session.py
   compiles this probe for x86_64 and runs it under Rosetta instead. */
#include <dlfcn.h>
#include <stdint.h>
#include <stdio.h>

int main(int argc, char **argv) {
    if (argc != 2) {
        fprintf(stderr, "usage: abi_probe LIBRARY\n");
        return 2;
    }
    void *library = dlopen(argv[1], RTLD_NOW);
    if (!library) {
        fprintf(stderr, "%s\n", dlerror());
        return 1;
    }
    uint32_t (*version)(void) = (uint32_t (*)(void))dlsym(library, "gw_abi_version");
    if (!version) {
        fprintf(stderr, "%s\n", dlerror());
        return 1;
    }
    printf("%u\n", version());
    return 0;
}
