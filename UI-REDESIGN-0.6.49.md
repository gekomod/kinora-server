# KINORA 0.6.49 — reference design implementation

The supplied `Main.dc.html` is a React/prototype export using custom `<sc-for>`, `<sc-if>` and `{{...}}` bindings plus sample/demo data. It cannot be copied as a working production page without replacing those bindings and its fake data.

This release applies its visual system to the actual ASP.NET Core/.NET 10 application: Figtree local fonts, violet palette, compact reference typography, rail navigation, card geometry, forms, tables, dashboard, media cards and responsive breakpoints. The existing app HTML structure, page IDs, API-driven JavaScript, and SQLite backend are retained so live data and current controls continue to work.

The .NET embedded asset endpoint now serves WOFF2 fonts with `font/woff2`.
