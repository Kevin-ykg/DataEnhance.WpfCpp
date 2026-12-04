// Optional SDK fallback: the main application remains usable for OpenCV tasks.
#include <iostream>
int wmain()
{
    std::cout << "ERROR HALCON SDK was not configured at build time. Configure HALCONROOT and rebuild.\n";
    return 1;
}
