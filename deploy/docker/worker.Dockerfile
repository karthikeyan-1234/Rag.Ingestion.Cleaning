# Build from the repository root:  docker build -f deploy/docker/worker.Dockerfile -t <registry>/rag-worker:1.0.0 .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Rag.Ingestion.Cleaning.csproj ./
COPY worker/Rag.Ingestion.Worker.csproj worker/
RUN dotnet restore worker/Rag.Ingestion.Worker.csproj
COPY . .
RUN dotnet publish worker/Rag.Ingestion.Worker.csproj -c Release -o /app --no-restore

# The default (not chiseled) image ships ICU, which Unicode NFKC normalisation needs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Rag.Ingestion.Worker.dll"]
