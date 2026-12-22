# bunny.net-storage-upload

This repository contains a utility for uploading and managing files in a Bunny.net Edge Storage Zone, with support for removing old files, purging the cache of related Pull Zones, and integration with GitHub Actions.

## Overview
The main project is implemented in .NET 10 and aims to simplify the automated upload of files to Bunny.net Storage. It is ideal for CI/CD pipelines, static website publishing, or large-scale content distribution. It can be used both locally and within GitHub Actions workflows.

## Features
- Upload of local files/directories to a Bunny.net Edge Storage Zone;
- Uploads only new or changed files (compared by SHA256);
- Optional automatic removal of remote files that no longer exist locally, done after the upload so the site is never left without files;
- `dry_run` to preview uploads and deletions;
- High level of parallelism, within the Bunny.net API limits, with automatic retries;
- Optional Purge Cache of Pull Zones linked to the Storage;
- Returns metrics such as total files uploaded, skipped, deleted and failed to GitHub Actions.

## Inputs

| Input | Required | Default | Description |
|---|---|---|---|
| `storage_zone` | yes | | Storage zone name or ID |
| `api_key` | yes | | Bunny account API key |
| `local_path` | yes | | Directory or file to upload |
| `remote_path` | no | root | Directory in the storage zone that receives the files |
| `remove_old_files` | no | `false` | Remove files in `remote_path` that do not exist in `local_path` |
| `purge_after_upload` | no | `false` | Purge the linked pull zones after the upload |
| `dry_run` | no | `false` | Only list what would be uploaded and deleted |

> With `remove_old_files: true`, everything in `remote_path` that is not in `local_path` is deleted. Use `dry_run: true` first if the zone also holds files from other sources.

## how to Use

```yaml
name: Deploy to BunnyCDN

on:
  workflow_dispatch:

jobs:
  build-and-deploy:
    runs-on: ubuntu-latest
    steps:
      - name: Checkout repository
        uses: actions/checkout@v7
      - name: Setup Node.js
        uses: actions/setup-node@v7
        with:
          node-version: '26'
      - name: Install dependencies and build
        working-directory: ./deploy-test
        run: |
          npm install
          npm run build 

      - name: Sync files to BunnyCDN
        id: bunny-sync 
        uses: ./ 
        with:
          storage_zone: ${{ secrets.BUNNY_STORAGE_ZONE }}
          api_key: ${{ secrets.BUNNY_API_KEY }}
          purge_after_upload: true
          local_path: './deploy-test/dist/'
          remove_old_files: true
```

### GitHub Actions
This utility is designed for seamless integration with GitHub Actions pipelines, enabling automated deployment of assets, static websites, or other content to Bunny.net Storage.

## License
Distributed under the [GNU GPL v3](LICENSE).
---
Developed by [rafael-meneses](https://github.com/rafael-meneses).
