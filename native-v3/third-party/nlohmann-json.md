# nlohmann/json source dependency

Native private-pipe host uses nlohmann/json 3.12.0 under MIT, copyright Niels
Lohmann 2013-2025. The exact upstream LICENSE.MIT accompanies bridge builds.

- Commit: `55f93686c01528224f448c19128836e7df245f72`
- Header: https://raw.githubusercontent.com/nlohmann/json/55f93686c01528224f448c19128836e7df245f72/single_include/nlohmann/json.hpp
- Published header SHA256: `aaf127c04cb31c406e5b04a63f1ae89369fccde6d8fa7cdda1ed4f32dfc5de63`
- License: https://raw.githubusercontent.com/nlohmann/json/55f93686c01528224f448c19128836e7df245f72/LICENSE.MIT
- Retrieved license SHA256: `46a65cffd1ea955132d95a8dd921640714a8d6b537d2e4e482d31145ae95b603`

Only the explicit bootstrap script downloads these files into the ignored
versioned cache. Bridge builds verify both hashes and never fetch dependencies.
