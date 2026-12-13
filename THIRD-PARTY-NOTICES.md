# 第三方组件与许可证声明

邻控的个人/商业许可只适用于邻控自身拥有或有权许可的代码、图标和文档，不覆盖第三方组件。

当前 Windows x64 自包含发布包使用 Microsoft .NET Runtime 和 Windows Desktop Runtime **10.0.16**。对应许可证及第三方通知随包保存在 [`THIRD-PARTY-NOTICES/`](THIRD-PARTY-NOTICES/) 目录：

- `dotnet-runtime-10.0.16/LICENSE-MSFT.TXT`：Windows .NET Library License。
- `dotnet-runtime-10.0.16/LICENSE.TXT`
- `dotnet-runtime-10.0.16/THIRD-PARTY-NOTICES.TXT`
- `dotnet-windowsdesktop-10.0.16/LICENSE`

这些文件从 .NET 10.0.16 Windows x64 runtime packages 和该版本 .NET Runtime 仓库随包带入，保留其原始版权和许可文本。微软的 [.NET 授权说明](https://github.com/dotnet/core/blob/main/license-information.md)说明 Windows .NET 产品发行版使用 .NET Library License，运行时第三方组件也有各自通知；这些许可证不因邻控的个人/商业许可而改变。

升级 .NET Runtime/Windows Desktop Runtime 版本时，应同步更新上述许可证文件和本说明中的版本号，再重新发布客户端压缩包。
