# A small VNC server to try the VNC viewer against: an 800x600 X display with a solid #3366cc background, x11vnc on 5900
# (password "postfree") and websockify on 6080 for the WebSocket path. The VNC tests build and start it themselves.
#
#   docker build -t postfree-vnc docker/vnc
#   docker run --rm -p 127.0.0.1:5900:5900 -p 127.0.0.1:6080:6080 postfree-vnc
FROM alpine:3.22
RUN apk add --no-cache xvfb x11vnc xsetroot websockify \
 && x11vnc -storepasswd postfree /etc/vncpass
EXPOSE 5900 6080
CMD ["sh", "-c", "Xvfb :0 -screen 0 800x600x24 -nolisten tcp -noreset & sleep 1; DISPLAY=:0 xsetroot -solid '#3366cc'; websockify 6080 localhost:5900 & exec x11vnc -display :0 -rfbauth /etc/vncpass -forever -shared -rfbport 5900 -quiet"]
