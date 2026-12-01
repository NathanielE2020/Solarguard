
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS base
WORKDIR /app
EXPOSE 10000

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY SolarGuard/SolarGuard.csproj SolarGuard/
RUN dotnet restore SolarGuard/SolarGuard.csproj

COPY . .
RUN dotnet publish SolarGuard/SolarGuard.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:10000
ENTRYPOINT ["dotnet", "SolarGuard.dll"]
