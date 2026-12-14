# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY BcExceptions.sln ./
COPY src/BcExceptions/BcExceptions.csproj src/BcExceptions/
COPY tests/BcExceptions.Tests/BcExceptions.Tests.csproj tests/BcExceptions.Tests/
RUN dotnet restore
COPY src/ src/
RUN dotnet publish src/BcExceptions -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
# bronze/silver/gold files, warehouse.db and the audit log live here (mounted as a volume by docker-compose)
RUN mkdir -p /data && chown $APP_UID /data
USER $APP_UID
ENV ASPNETCORE_URLS=http://+:8080 \
    Data__Dir=/data \
    Explainer__Mode=mock
EXPOSE 8080
ENTRYPOINT ["dotnet", "BcExceptions.dll"]
