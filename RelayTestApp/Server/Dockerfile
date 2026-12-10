# CursorParty room server image. Built by build_and_push.bat from the headless Linux export
# (build/roomserver), which is a self-contained .NET Godot build.
FROM mcr.microsoft.com/dotnet/runtime-deps:8.0

# brainCloud environment this image talks to. Set per image by build_and_push.bat.
ARG BC_ENV=prod
ARG S2S_URL=https://api.braincloudservers.com/s2sdispatcher

WORKDIR /home/app/server
COPY --chown=app:app . .
RUN chmod +x CursorPartyServer.x86_64

USER app
ENV HOME=/home/app \
    BC_ENV=${BC_ENV} \
    S2S_URL=${S2S_URL}

# Players connect here over WebSocket. Map it as 9000/tcp in the portal's server config.
EXPOSE 9000/tcp

ENTRYPOINT ["./CursorPartyServer.x86_64", "--headless"]
