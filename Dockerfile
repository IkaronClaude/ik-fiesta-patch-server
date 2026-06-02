# ik-fiesta-patch-server -- Linux patch server (serve + authenticated upload).
#
# Serves patch-index.json + patches/*.zip over HTTP, and accepts authenticated
# uploads (PUT, X-Api-Key) when PATCH_API_KEY is set -- so a build agent can
# `fiesta-patch upload` to it. The image bakes no patch data; mount your data
# dir at /patches:
#   docker run -p 80:80 -e PATCH_API_KEY=secret \
#       -v /path/to/patch-output:/patches ik-fiesta-patch-server
# Leave PATCH_API_KEY unset for a serve-only (read-only) deployment.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Fiesta.PatchServer/Fiesta.PatchServer.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV PATCH_DIR=/patches
ENV ASPNETCORE_HTTP_PORTS=80
EXPOSE 80
VOLUME ["/patches"]
ENTRYPOINT ["dotnet", "Fiesta.PatchServer.dll"]
