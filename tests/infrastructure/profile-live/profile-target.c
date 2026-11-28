#include <stdio.h>
#include <time.h>

int main(void)
{
    clock_t start = clock();
    volatile unsigned long value = 1;
    while (clock() - start < 3 * CLOCKS_PER_SEC) {
        for (unsigned int i = 0; i < 100000; ++i) {
            value = value * 1664525UL + 1013904223UL;
        }
    }
    puts("P4E_PROFILE_TARGET_COMPLETED");
    return 0;
}
