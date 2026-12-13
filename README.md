---
title: FediProfile - The Decentralized Link-in-Bio
description: A federated profile for your links, badges, and public activity.
---

Your links, badges, and identity - powered by the Fediverse.  
The open-source, federated alternative to Linktree.

## What is FediProfile?

FediProfile is a free, privacy-respecting link-in-bio tool built on ActivityPub. Your profile page is itself a first-class Fediverse actor — people on Mastodon, Pleroma, Misskey, and any other ActivityPub platform can discover and interact with it directly.

It's designed for two audiences:

**Newcomers** — A clean, fast link-in-bio with no trackers, no ads, and no account lock-in. It also serves as a gateway into the Fediverse: your profile link is an ActivityPub actor, encouraging exploration of open platforms.

**Fediverse power users** — If you juggle multiple accounts (Mastodon, Pixelfed, Loops, a federated blog…), FediProfile gives you a single persona to share. It can automatically boost content from your other accounts or publish public GitHub activity, and has its own ActivityPub inbox — including the ability to receive and display verifiable badges issued through [BadgeFed](https://badgefed.org).

## Features

- **Unlimited Links** — Add as many links as you want, organize them your way.
- **ActivityPub Native** — Your profile is discoverable and followable from any Fediverse instance.
- **GitHub activity** — Enable AutoBoost on a GitHub account profile link to publish its public Atom feed as Notes from your FediProfile actor. The initial import includes activity from seven days before the link was added; subsequent activity is imported periodically. GitHub controls which events appear in its feed, and private activity is not imported. Notes link back to GitHub. Replies in the Fediverse are not monitored; use GitHub for discussion.
- **RSS and Atom publishing** — Opt in to publish recent items from a public feed as Notes from your FediProfile actor. The Notes link to the original items; they are not boosts from the original account.
- **Badge Collection** — Receive and showcase verifiable badges from issuers across the Fediverse via [BadgeFed](https://badgefed.org).
- **Login with Mastodon** — No new password required. Authenticate with your existing Mastodon account from any instance.
- **Auto-Boost & Relay** — Consolidate your Fediverse presence by automatically boosting posts from your other accounts.
- **Self-Hostable** — Run your own instance with full control over your data.
- **No Tracking** — Zero analytics sold, zero ads, zero corporate surveillance.

## How It Works

1. **Sign in with Mastodon** — Enter your instance domain and authorize FediProfile.
2. **Pick your username** — Choose a short, memorable slug. Your profile goes live instantly.
3. **Add links & badges** — Drop in your links. Badges arrive automatically from issuers across the Fediverse.

### Publish a public feed

1. Add a link containing the direct, public HTTPS URL of an RSS 2.0 or Atom feed.
2. Select the RSS icon and save the link.
3. Enable AutoBoost on the saved link.

FediProfile validates the feed before enabling it and checks it approximately every five minutes. It imports eligible entries from at most the last seven days, subject to the link creation date. Each entry needs an HTTPS link, a publication date (or an Atom updated date), and either a title or an RSS description. Notes contain the title or a short description excerpt and a link, not the full article or media. Provider feeds can omit items, change, or rate-limit requests. Polling failures are logged.

This is one-way publishing, not a native boost or a bridge for replies and likes. Replies to these Notes are not monitored. Disable AutoBoost before changing the feed URL or RSS icon.

### Choose a profile theme

Choose **Business Blue** in the profile editor for a professional blue layout with
compact, two-column links and a badge and activity sidebar. On smaller screens,
sections stack and links switch to a single column. Light and dark appearances
follow your device settings. It is an optional theme; existing and new profiles
keep their current default unless changed.

### Manage your profile

Open `/admin/` after signing in. Use the sidebar to manage your profile and links,
followers, badges, recent posts, and preferences. On smaller screens, swipe or
scroll the section navigation horizontally.

Add public hashtags in the **Tags** field and select **Save Profile**. Separate tags
with spaces or commas; the `#` prefix is optional. Profiles support up to 10 unique
tags, each containing up to 30 Unicode letters, numbers, or underscores. Tags are
normalized to lowercase, duplicates are removed, and an empty field clears them.
Tags appear on your public profile and can be used to discover matching public profiles.
When creating a profile from a Mastodon account, supported hashtags in its public
bio and ActivityPub hashtag metadata are prepopulated, up to the profile tag limit.
You can edit or remove these tags; existing profiles are not overwritten on login.

Each user database stores tags in `ProfileTags(Tag)`. Profile saves atomically
mirror them into the domain database's `ProfileTags(UserSlug, Tag, DisplayName,
AvatarUrl)` table, indexed by tag for search without scanning user databases.
Profile names and avatars are mirrored from the public profile settings for search
results. Existing databases gain these tables and columns automatically. Tags are
also published as `_fediprofile.tags` in the profile's actor JSON. Deleting a user
removes their domain tag index entries.

Browse matching profiles at `/tags/#fediverse`; search is public and paginated.
The JSON endpoint is `/api/tags/fediverse`, with an optional `offset` query
parameter for subsequent pages.

Save your profile to publish changes to your name, bio, and photo. Links have their
own save actions; the public profile link opens the published version in a new tab.
Account deletion is separate under **Account** and requires your username to confirm.

Instance owners can open **Instance settings** from the sidebar to manage branding,
people, badge issuers, background jobs, and databases. User creation and advanced
maintenance are expandable sections under **People**.

## Getting Started

Choose one of the following ways to start FediProfile.

If you want admin access, set these environment variables before starting the app:

```bash
export AdminAuthentication__MastodonUser=mapache
export AdminAuthentication__MastodonDomain=hachyderm.io
```

After signing in with that Mastodon account, instance administration is available at
`/admin/root` or through **Instance settings** in the profile sidebar.

### Run a Precompiled .NET Build

Use this if you want to run FediProfile without building from source.

Prerequisites:

- A Mastodon account (on any instance) for authentication

Download the latest Windows or Linux release from:

https://github.com/tryvocalcat/fediprofile/releases/

Then extract the archive and run the app.

Windows:

```powershell
Expand-Archive .\fediprofile-windows.zip .\fediprofile-windows
cd .\fediprofile-windows
.\FediProfile.exe
```

Linux:

```bash
tar -xzf fediprofile-linux.tar.gz
cd fediprofile-linux
chmod +x ./FediProfile
./FediProfile
```

The precompiled app listens on `http://localhost:5000` by default unless you set `ASPNETCORE_URLS`.

### Clone, Build, and Run from Source

Use this if you want to develop locally or build the app yourself.

Prerequisites:

- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- A Mastodon account (on any instance) for authentication

```bash
git clone https://github.com/tryvocalcat/fediprofile.git
cd fediprofile/src/FediProfile
dotnet run
```

When started with `dotnet run`, the app uses `http://localhost:5099` by default.

### Run with Docker

Use this if you want an isolated deployment with persistent data and generated profile files.

Prerequisites:

- [Docker](https://www.docker.com/)
- A local `appsettings.json` file based on `src/FediProfile/appsettings.json.example`

```sh
docker run -d -p 8080:8080 --name fediprofile \
  -v $(pwd)/fediprofile/data:/app/App_Data \
  -v $(pwd)/fediprofile/appsettings.json:/app/appsettings.json \
  -v $(pwd)/fediprofile/uploads:/app/wwwroot/uploads \
  -e DB_DATA="/app/data" \
  -e ASPNETCORE_URLS="http://+:8080" \
  ghcr.io/tryvocalcat/fediprofile:latest
```

This publishes FediProfile at `http://localhost:8080`, stores SQLite databases under `/app/data`, and persists generated profile pages under `/app/wwwroot/profiles`.

### Configuration

Edit `appsettings.json` to configure your instance:

```json
{
  "AdminAuthentication": {
    "MastodonUser": "your-mastodon-username",
    "MastodonDomain": "your-instance.social"
  },
  "Domains": ["localhost", "localhost:5099"],
  "DomainConfig": {
    "localhost": {
      "SingleUserInstance": false
    }
  },
  "SingleUserInstance": false,
  "RegistrationOpen": true,
  "InvitationCode": "",
  "Authentication": {
    "LinkedIn": {
      "ClientId": "",
      "ClientSecret": "",
      "UseProfileBasicInfo": false
    }
  }
}
```

| Key | Description |
|---|---|
| `AdminAuthentication` | Mastodon account that has admin access to the instance |
| `Domains` | Domains this instance will respond to |
| `DomainConfig.{domain}.SingleUserInstance` | Optional per-domain override; falls back to the root-level `SingleUserInstance` value |
| `SingleUserInstance` | Default for all domains. If omitted it is treated as `false` |
| `RegistrationOpen` | Set to `true` to allow new sign-ups |
| `InvitationCode` | Optional invite code required for registration |
| `Authentication.LinkedIn.UseProfileBasicInfo` | Enable `r_profile_basicinfo` and the `identityMe` fetch only after LinkedIn has approved that scope |

### Self-Hosting in Production

```bash
dotnet publish -c Release -r linux-x64
```

Deploy the output from `bin/Release/net9.0/linux-x64/publish/` behind a reverse proxy (nginx, Caddy, etc.) with HTTPS enabled — ActivityPub federation requires a valid TLS certificate.

## Project Structure

```
src/FediProfile/
├── Components/        # Blazor pages & layouts
├── Controllers/       # ActivityPub inbox endpoints
├── Core/              # ActivityPub & actor helpers
├── Identity/          # Mastodon OAuth integration
├── Models/            # Data models (actors, badges, links, etc.)
├── Services/          # Database, crypto, follow, profile services
├── wwwroot/           # Static assets & generated profiles
├── Program.cs         # App entry point & service registration
└── appsettings.json   # Configuration
```

## Tech Stack

- **Runtime:** .NET 9.0 / ASP.NET Core
- **UI:** Blazor Server
- **Database:** SQLite (zero-config, file-based)
- **Auth:** Mastodon OAuth
- **Protocol:** ActivityPub / ActivityStreams

## Comparison

| Feature | FediProfile | Linktree | Others |
|---|---|---|---|
| Unlimited links | ✓ Free | ✓ Free | Varies |
| Federated identity | ✓ | ✗ | ✗ |
| Badge / credential system | ✓ Built-in | ✗ | ✗ |
| ActivityPub integration | ✓ Native | ✗ | ✗ |
| Self-hostable | ✓ | ✗ | Some |
| Open source | ✓ | ✗ | Some |
| No tracking / analytics sold | ✓ | ✗ | ✗ |
| Price | Free forever | Free / $9+ | Varies |

## Contributing

Contributions are welcome! Here's how to get involved:

1. **Fork** the repository
2. **Create a branch** for your feature or fix: `git checkout -b my-feature`
3. **Commit** your changes: `git commit -m "Add my feature"`
4. **Push** to your fork: `git push origin my-feature`
5. **Open a Pull Request** against `main`

If you find a bug or have an idea, [open an issue](https://github.com/tryvocalcat/fediprofile/issues).

## Support

FediProfile is free and open source. If it's useful to you, consider buying me a coffee to help cover hosting costs and fuel development:

[![Ko-fi](https://img.shields.io/badge/Ko--fi-Support%20FediProfile-ff5e5b?logo=ko-fi&logoColor=white)](https://ko-fi.com/mahopacheco)

## License

Licensed under the [GNU Lesser General Public License v3](LICENSE.md).
