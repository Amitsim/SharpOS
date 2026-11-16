#include "ulib.h"

int main(void)
{
    sys_print("child:");
    for (int i = 0; i < sys_argc; i++) {
        sys_print(" ");
        sys_print(sys_argv[i]);
    }
    sys_print("\n");
    return 42;
}