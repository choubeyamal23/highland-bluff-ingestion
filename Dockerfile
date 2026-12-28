FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /build
COPY src/Highland.Api.csproj src/
RUN dotnet restore src/Highland.Api.csproj
COPY src/ src/
COPY fixtures/ fixtures/
RUN dotnet publish src/Highland.Api.csproj -c Release -o /output --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /output/ ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Highland.Api.dll"]
