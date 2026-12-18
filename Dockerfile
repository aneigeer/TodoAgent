# Multi-stage Linux container for TodoAgent headless MCP Server (zero ASP.NET Core dependency)
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY Directory.Build.props .editorconfig TodoAgent.sln ./
COPY src/TodoAgent.Analyzers/TodoAgent.Analyzers.csproj src/TodoAgent.Analyzers/
COPY src/TodoAgent.Domain/TodoAgent.Domain.csproj src/TodoAgent.Domain/
COPY src/TodoAgent.Agent/TodoAgent.Agent.csproj src/TodoAgent.Agent/
COPY src/TodoAgent.Infrastructure/TodoAgent.Infrastructure.csproj src/TodoAgent.Infrastructure/
COPY src/TodoAgent.McpServer/TodoAgent.McpServer.csproj src/TodoAgent.McpServer/

RUN dotnet restore src/TodoAgent.McpServer/TodoAgent.McpServer.csproj -p:IncludeLocalWhisperRuntime=false

COPY src/TodoAgent.Analyzers/ src/TodoAgent.Analyzers/
COPY src/TodoAgent.Domain/ src/TodoAgent.Domain/
COPY src/TodoAgent.Agent/ src/TodoAgent.Agent/
COPY src/TodoAgent.Infrastructure/ src/TodoAgent.Infrastructure/
COPY src/TodoAgent.McpServer/ src/TodoAgent.McpServer/

RUN dotnet publish src/TodoAgent.McpServer/TodoAgent.McpServer.csproj \
    --configuration Release \
    --no-restore \
    -p:IncludeLocalWhisperRuntime=false \
    -warnaserror \
    -o /app/publish

# Lightweight .NET 8 console runtime image (no ASP.NET Core framework bloat)
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS runtime
WORKDIR /app

RUN mkdir -p /data && chown -R app:app /data /app
USER app

ENV TODOAGENT_DB_PATH=/data/todoagent.db
VOLUME ["/data"]

COPY --from=build /app/publish ./
ENTRYPOINT ["dotnet", "TodoAgent.McpServer.dll"]
