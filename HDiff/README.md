# hdiff.lib

`hdiff.vcxproj` 生成 Windows x64 静态库。HyperLauncher 的 Native AOT 发布调用该工程，使用 `DirectPInvoke` 链接 `hdiff_apply`。源码均已固定版本，构建时无需访问网络。可以用 Visual Studio MSBuild 单独生成库。

```powershell
MSBuild HDiff\hdiff.vcxproj -p:Configuration=Release -p:Platform=x64
```

| 源码 | 版本 |
| --- | --- |
| [HDiffPatch](https://github.com/sisong/HDiffPatch/tree/3b9dca715ca492873bf2c49e22e5d5b7d2a78620) | 5.1.3 |
| [zlib](https://github.com/madler/zlib/tree/da607da739fa6047df13e66a2af6b8bec7c2a498) | 1.3.2 |
| [Zstandard](https://github.com/facebook/zstd/tree/f8745da6ff1ad1e7bab384bd1f9d742439278e99) | 1.5.7 |
| [LZMA SDK](https://github.com/sisong/lzma/tree/44809544b95bbf2dccec75d954657ff76fc349ff) | `4480954` |
| [bzip2](https://github.com/sisong/bzip2/tree/fbc4b11da543753b3b803e5546f56e26ec90c2a7) | `fbc4b11` |
| [LZ4](https://github.com/lz4/lz4/tree/ebb370ca83af193212df4dcbadcc5d87bc0de2f0) | 1.10.0 |

`zstddeclib.c` 由 Zstandard 的 `build/single_file_libs/create_single_file_decoder.sh` 生成。`zstd-prefix.h` 为该编译单元的外部定义添加前缀，合并输出中的宏重定义处保留对应的外部前缀。更新 Zstandard 版本时可用 `dumpbin /symbols zstddeclib.obj` 核对符号。zlib 使用 `Z_PREFIX` 并重命名 `z_errmsg`。这些前缀将两套解码器与 .NET 自带的库隔离。

HDiffPatch 解压插件适配头有三类本地调整，分别是包含路径、解码内存上限和标准 zlib 流头兼容。
