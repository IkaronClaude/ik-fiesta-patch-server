# ik-fiesta-patch-server — Linux patch server (nginx).
# Serves the packer's output (patches/ + patch-index.json) over HTTP. The image
# bakes no patch data; mount your output dir at runtime:
#   docker run -p 80:80 -v /path/to/patch-output:/usr/share/nginx/html:ro ik-fiesta-patch-server
# nginx's default mime.types already cover .zip (application/zip) and .json.
FROM nginx:alpine
EXPOSE 80
