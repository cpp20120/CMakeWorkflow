#if defined(__linux__)
#define _POSIX_C_SOURCE 200809L
#endif
#include <stdio.h>
#include <string.h>
#include <time.h>

#ifdef _WIN32
#include <windows.h>
#endif

int main(int argc, char **argv)
{
    clock_t start = clock();
    volatile unsigned long value = 1;
    while (clock() - start < 3 * CLOCKS_PER_SEC) {
        for (unsigned int i = 0; i < 100000; ++i) {
            value = value * 1664525UL + 1013904223UL;
        }
    }
#ifdef _WIN32
    if (argc == 2 && strcmp(argv[1], "--scheduler") == 0) {
        /* Bound a sequence of running periods with timer wakeups. */
        for (unsigned int wake = 0; wake < 100; ++wake) {
            Sleep(2);
            for (unsigned int i = 0; i < 100000; ++i) {
                value = value * 1664525UL + 1013904223UL;
            }
        }
    }
#elif defined(__linux__)
    if (argc == 2 && strcmp(argv[1], "--scheduler") == 0) {
        const struct timespec delay = { .tv_sec = 0, .tv_nsec = 2000000 };
        for (unsigned int wake = 0; wake < 100; ++wake) {
            nanosleep(&delay, NULL);
            for (unsigned int i = 0; i < 100000; ++i) {
                value = value * 1664525UL + 1013904223UL;
            }
        }
    }
#else
    (void)argc;
    (void)argv;
#endif
    puts("P4E_PROFILE_TARGET_COMPLETED");
    return 0;
}
