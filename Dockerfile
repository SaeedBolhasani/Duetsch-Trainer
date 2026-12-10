FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props DeutschTrainer.slnx ./
COPY src/DeutschTrainer.Core/DeutschTrainer.Core.csproj src/DeutschTrainer.Core/
COPY src/DeutschTrainer.Bot/DeutschTrainer.Bot.csproj src/DeutschTrainer.Bot/
COPY tests/DeutschTrainer.Tests/DeutschTrainer.Tests.csproj tests/DeutschTrainer.Tests/
RUN dotnet restore DeutschTrainer.slnx
COPY src/ src/
COPY tests/ tests/
COPY lessons/ lessons/
COPY samples/ samples/
RUN dotnet test DeutschTrainer.slnx -c Release --no-restore
RUN dotnet publish src/DeutschTrainer.Bot/DeutschTrainer.Bot.csproj -c Release --no-restore -o /out
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends python3 python3-venv python3-pil fonts-dejavu-core ca-certificates \
    && python3 -m venv /opt/speech \
    && /opt/speech/bin/pip install --no-cache-dir edge-tts==7.3.1 \
    && rm -rf /var/lib/apt/lists/*
ENV PATH="/opt/speech/bin:${PATH}"
WORKDIR /app
COPY --from=build /out/ ./
COPY lessons/ ./lessons/
RUN mkdir -p /data && chown "$APP_UID" /data
ENV TRAINER_DB=/data/trainer.db TRAINER_LESSONS=/app/lessons
USER $APP_UID
ENTRYPOINT ["dotnet", "DeutschTrainer.Bot.dll"]
