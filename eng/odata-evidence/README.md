# OData evidence (validation screenshots)

Tools to capture the OData feature's evidence as screenshots, following the repository's `validation-screenshots/`
convention (git-ignored). They show real output; they compute nothing.

- `render.py OUT.html "Title" "Heading=log" …`: renders logs (for example `validation-screenshots/odata/logs/*`
  from `eng/odata-sample-ci.sh`, or `dotnet test` output) as an HTML page to capture with a browser.
- `serve.py [port] [sample-url]` and `grid.html`: a plain HTML page that builds OData URLs from its controls (filter,
  sort, expand, paging) and calls the native sample through a small forwarding server, as a front end would.

Run the sample with `eng/odata-sample-ci.sh <rid> --keep` (the databases stay up), start a published binary on port
5280, then `python3 -I eng/odata-evidence/serve.py` and open http://127.0.0.1:5299/.
