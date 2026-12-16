# TodoAgent

[![CI](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml/badge.svg)](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml)

A local-first desktop Todo application built with **Avalonia 11**, **SQLite + FTS5**, and a **guarded, human-in-the-loop AI planning agent**.

> **Status**: Module 1 (Engineering Skeleton & CI) bootstrapped. Full specification, architecture ADRs, and usage guide will be completed in Module 6.

## Solution Structure

```text
TodoAgent/
├── Directory.Build.props             # Unified Nullable, latest analyzers, warnings as errors
├── TodoAgent.sln
├── .github/workflows/ci.yml          # Cross-platform CI (Ubuntu + Windows)
├── src/
│   ├── TodoAgent.Domain/             # Pure C# domain models, business rules, interfaces (zero external deps)
│   ├── TodoAgent.Infrastructure/     # SQLite + FTS5 repository, settings store, Serilog
│   ├── TodoAgent.Agent/              # Planning agent state machine, read-only tools, validator gate, LLM clients
│   └── TodoAgent.Desktop/            # Avalonia 11 desktop UI + CommunityToolkit.Mvvm
└── tests/
    └── TodoAgent.Tests/              # xUnit tests grouped by Domain / Infrastructure / Agent / ViewModels
```

## Quick Start

Requires [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet restore TodoAgent.sln
dotnet build TodoAgent.sln
dotnet test TodoAgent.sln
dotnet run --project src/TodoAgent.Desktop
```
