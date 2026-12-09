// HALCON SDK 可选。缺少 SDK 时由此程序提供转换错误信息。
#include <iostream>
int wmain()
{
    std::cout << "ERROR 当前转换程序未链接 HALCON SDK。请在 build.local.props 中设置 HalconRoot，再重新构建。\n";
    return 1;
}
