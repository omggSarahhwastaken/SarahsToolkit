Sarah's Toolkit

Website: https://omggsarahhwastaken.github.io/ · Discord: https://discord.gg/BQHNEKB9Q8

A Windows cleanup, debloat and optimization app. It started as the GUI version of Sarah's Optimizer, same idea: aggressive cleanup, conservative debloat. Inspired by Winhance, but all the code here is original.

Cleanup has Quick Clean for the fast stuff (temps, caches, shader caches, browsers) and Full Clean for everything, including update caches and log bloat. Debloat only removes what you check. Edge, Copilot, Xbox, OneDrive, Solitaire, Clipchamp, Media Player, Films & TV and Office Hub are never on the list. Optimize and Customize are registry tweaks you can apply and revert, with live checks so you can see what is already on. Tools has a DNS selector, a service optimizer, SSD ReTrim, network rescue and an update check.

Most of the behavior lives in JSON files under src/SarahsToolkit/Data. They are built into the exe, so the lists only change with a new build.

To build it you need Windows 10/11 and the .NET 10 SDK, then dotnet build -c Release. The exe lands in src/SarahsToolkit/bin/Release/net10.0-windows10.0.17763. It asks for admin when it launches, that is expected. SmartScreen may flag it too since it is unsigned.
