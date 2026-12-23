# OpenSimulator Documentation

## For User Documentation see the OpenSimulator Wiki:

This area is for developer documentation. If you're looking for user level
documentation, please visit the official OpenSimulator Wiki.  
**Configuring and Running OpenSimulator**
- http://opensimulator.org/wiki/Configuration

## Primary Developer Documentation is also in the Wiki:
**Developer Documentation Home**
- http://opensimulator.org/wiki/Development

## Building the doxygen Souce Documentation

OpenSimulator source code includes partial documentation that can be used
by doxygen to generate HTML developer docs and SVG ULM class diagrams.
The /doc directory in the source code repository is for building the doxygen
documentation.

**These docs will need a significant amount of disk space (approximately
200+ MB and 10,000+ files).** Note that the docs can be built directly on
your github fork using a workflow action and pushed to your github pages
hosting for viewing.

### To Build Docs Locally

After checking out the repo you can build the HTML documentation:

```
cd docs
doxygen doxygen.conf
```

If you have nant installed you can also build the docs with this command:

```
nant doxygen
```

### To Build Docs on Github using a Workflow Action

This sample action will generate updated doxygen documentation weekly. It takes
care of installing doxygen and graphviz, then pushes the results docs to your
github page area where it can be viewed. You can edit the script is needed to
build on each merge, or build from a specific branch instead of master, etc.
Add to an existing action file or a new `.github/workflows/docs.yaml` file.

```
name: Build and Publish OpenSimulator Docs

on:
  workflow_dispatch:
  schedule:
    - cron: '0 4 * * 0' # Weekly on Sundays at 04:00 UTC

permissions:
  contents: read
  pages: write
  id-token: write

concurrency:
  group: pages
  cancel-in-progress: true

jobs:
  build-and-deploy:
    runs-on: ubuntu-latest
    environment:
      name: github-pages
      url: ${{ steps.deployment.outputs.page_url }}
    steps:
      - name: Checkout repository
        uses: actions/checkout@v7

      - name: Install Doxygen and Graphviz
        run: |
          sudo apt-get update
          sudo apt-get install -y doxygen graphviz

      - name: Generate HTML and SVG docs
        working-directory: doc
        run: |
          rm -rf html
          doxygen doxygen.conf

      - name: Remove .map and .md5 files and add .nojekyll
        run: |
          find doc/html -type f \( -name '*.map' -o -name '*.md5' \) -delete
          touch doc/html/.nojekyll
          test -f doc/html/index.html

      - name: Upload Pages artifact
        uses: actions/upload-pages-artifact@v5
        with:
          path: doc/html

      - name: Deploy to GitHub Pages
        id: deployment

        uses: actions/deploy-pages@v5
```

## Useful third-party documentation for OpenSimulator developers

### Benthic Project OpenSimulator & OpenMetaverse Documentation
Excellent high-level documentation on OpenSimulator and Open Metaverse standard protocols by puffball
- https://benthic-mmo.github.io/

### OpenSimulator Technical Help
OpenSimulator documentation by Jagga Meredith
- https://osimdev.org/wiki/

### Second Life Wiki: Linden Lab Structured Data Protocol Stack
The original docs for the LLSD UDP, XML, and XML-RPC protocols.
- https://wiki.secondlife.com/wiki/Protocol
