# Third-party components

The application bundles components from these projects. Their licenses apply
to those components, not automatically to this application's own source code.

- [.NET](https://github.com/dotnet/runtime): MIT and third-party notices.
- [Windows App SDK](https://github.com/microsoft/WindowsAppSDK): MIT and
  component-specific notices.
- [Visual C++ runtime](https://learn.microsoft.com/visualstudio/releases/2022/redistribution):
  Microsoft's redistributable runtime terms.
- [CPython](https://www.python.org/): Python Software Foundation license;
  the complete license is in `python\LICENSE.txt`.
- [PyiCloud](https://github.com/timlaing/pyicloud): MIT.
- [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore): MIT.
- [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw): Apache-2.0.
- [SQLite](https://sqlite.org/): public domain.

Release ZIPs preserve the available .NET/NuGet licenses and notices under
`licenses`. Python packages retain their distribution metadata and license
files under `python\Lib\site-packages\*.dist-info`. Exact Python dependency
versions are recorded in `worker\requirements-lock.txt`.

This is an unofficial application and is not affiliated with or endorsed by
Apple. Apple, iCloud, and Apple Reminders are trademarks of Apple Inc.
