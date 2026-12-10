# Built with ./{{clientRoot}} as the context, so every COPY below is relative to that
# directory — not to the repository root.
FROM node:22-alpine AS build
WORKDIR /src
COPY package*.json ./
# package.json may pin npm (packageManager: npm@x.y.z); the lockfile was written by that npm, and an
# older one calls it out of sync. npm ci is the reproducible install; npm install covers a lockfile
# that has drifted from package.json.
RUN pin=$(node -p "(/^npm@([0-9]+\.[0-9]+\.[0-9]+[0-9A-Za-z.-]*)/.exec(require('./package.json').packageManager || '') || [])[1] || ''") \
    && if [ -n "$pin" ]; then npm install -g "npm@$pin"; fi
RUN npm ci || npm install
COPY . .
RUN {{rawBuildCommand}}

FROM nginx:alpine
COPY nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /src/{{outputDirectory}} /usr/share/nginx/html
EXPOSE 80
