@echo off
dotnet build "%~dp0src\RedStar.Cli\RedStar.Cli.csproj" || exit /b
dotnet build "%~dp0src\RedStar.Agent\RedStar.Agent.csproj"
