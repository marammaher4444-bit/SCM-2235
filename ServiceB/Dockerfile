FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY publish/ServiceB/ .
EXPOSE 5290
ENTRYPOINT ["dotnet", "ServiceB.dll"]
