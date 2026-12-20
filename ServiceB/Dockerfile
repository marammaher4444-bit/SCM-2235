FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ServiceB/ServiceB.csproj ServiceB/
RUN dotnet restore ServiceB/ServiceB.csproj

COPY ServiceB/ ServiceB/
WORKDIR /src/ServiceB

RUN dotnet publish ServiceB.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

COPY --from=build /app/publish .

EXPOSE 5290

ENTRYPOINT ["dotnet", "ServiceB.dll"]


