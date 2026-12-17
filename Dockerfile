# Multi-stage Linux container for TodoAgent headless MCP Server (read-only tools + Hybrid Search + Guardrail)
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY Directory.Build.props TodoAgent.sln ./
COPY src/TodoAgent.Domain/TodoAgent.Domain.csproj src/TodoAgent.Domain/
COPY src/TodoAgent.Agent/TodoAgent.Agent.csproj src/TodoAgent.Agent/
COPY src/TodoAgent.Infrastructure/TodoAgent.Infrastructure.csproj src/TodoAgent.Infrastructure/
COPY src/TodoAgent.McpServer/TodoAgent.McpServer.csproj src/TodoAgent.McpServer/

RUN dotnet restore src/TodoAgent.McpServer/TodoAgent.McpServer.csproj -p:IncludeLocalWhisperRuntime=false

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

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

RUN mkdir -p /data && chown -R app:app /data /app
USER app

ENV TODOAGENT_DB_PATH=/data/todoagent.db
VOLUME ["/data"]

COPY --from=build /app/publish ./
ENTRYPOINT ["dotnet", "TodoAgent.McpServer.dll"]
