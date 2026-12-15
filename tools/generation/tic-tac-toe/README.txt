Tic-tac-toe is a local two-player game. It does not require Internet access.

Serve the extracted site/ directory over HTTP so the browser can load its
JavaScript modules. From inside site/:

    python -m http.server 8080 --bind 127.0.0.1

Then open http://127.0.0.1:8080/. Keep the runtime/ directory next to index.html.
