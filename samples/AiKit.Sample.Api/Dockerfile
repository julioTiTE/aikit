# Imagem do exemplo do AiKit (multi-stage). Construa a partir da RAIZ do repositório:
#   docker build -f samples/AiKit.Sample.Api/Dockerfile -t aikit-exemplo .
#   docker run -p 8080:8080 -e AiKit__Chat__Endpoint=http://host.docker.internal:11434 aikit-exemplo
# O modelo (Ollama) fica FORA da imagem. Configuração e segredos só por variável de ambiente.

# ── 1. compilar ──
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Primeiro só os projetos: a restauração vira uma camada em cache enquanto os .csproj não mudam
COPY Directory.Build.props Directory.Packages.props ./
COPY src/AiKit.Core/AiKit.Core.csproj src/AiKit.Core/
COPY src/AiKit.Rag/AiKit.Rag.csproj src/AiKit.Rag/
COPY src/AiKit.Rag.Whisper/AiKit.Rag.Whisper.csproj src/AiKit.Rag.Whisper/
COPY src/AiKit.Extract/AiKit.Extract.csproj src/AiKit.Extract/
COPY src/AiKit.AspNetCore/AiKit.AspNetCore.csproj src/AiKit.AspNetCore/
COPY src/AiKit.Mcp/AiKit.Mcp.csproj src/AiKit.Mcp/
COPY src/AiKit.Studio/AiKit.Studio.csproj src/AiKit.Studio/
COPY src/AiKit.Agents/AiKit.Agents.csproj src/AiKit.Agents/
COPY src/AiKit.Agents.Framework/AiKit.Agents.Framework.csproj src/AiKit.Agents.Framework/
COPY src/AiKit.Agents.Postgres/AiKit.Agents.Postgres.csproj src/AiKit.Agents.Postgres/
COPY src/AiKit.Observability/AiKit.Observability.csproj src/AiKit.Observability/
COPY src/AiKit.Redis/AiKit.Redis.csproj src/AiKit.Redis/
COPY src/AiKit.RabbitMQ/AiKit.RabbitMQ.csproj src/AiKit.RabbitMQ/
COPY src/AiKit.Sqs/AiKit.Sqs.csproj src/AiKit.Sqs/
COPY src/AiKit.Graph/AiKit.Graph.csproj src/AiKit.Graph/
COPY src/AiKit.Graph.Neo4j/AiKit.Graph.Neo4j.csproj src/AiKit.Graph.Neo4j/
COPY src/AiKit.Grpc/AiKit.Grpc.csproj src/AiKit.Grpc/
COPY src/AiKit.OpenApi/AiKit.OpenApi.csproj src/AiKit.OpenApi/
COPY samples/AiKit.Sample.Api/AiKit.Sample.Api.csproj samples/AiKit.Sample.Api/
RUN dotnet restore samples/AiKit.Sample.Api/AiKit.Sample.Api.csproj
COPY src/ src/
COPY samples/AiKit.Sample.Api/ samples/AiKit.Sample.Api/
RUN dotnet publish samples/AiKit.Sample.Api/AiKit.Sample.Api.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# ── 2. rodar (só o runtime, sem SDK nem código-fonte) ──
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0
EXPOSE 8080
# Áudio e vídeo no RAG (R8), opcional: docker build --build-arg MIDIA=true …  (libgomp: Whisper; ffmpeg: MP3, MP4…)
ARG MIDIA=false
RUN if [ "$MIDIA" = "true" ]; then apt-get update && apt-get install -y --no-install-recommends libgomp1 ffmpeg && rm -rf /var/lib/apt/lists/*; fi
# Usuário sem privilégios que a imagem oficial já traz (não roda como root)
USER $APP_UID
ENTRYPOINT ["dotnet", "AiKit.Sample.Api.dll"]
