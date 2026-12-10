# Gitea

The **Gitea** widget shows the pull requests of your own Gitea server: the ones waiting for your review, your own open
pull requests with their CI state, and how many notifications are unread.

It is read-only. The agent only reads; it never creates, changes, comments on or merges anything in Gitea. The phone
cannot open a Gitea pull request either, so the widget only shows them.

## Set it up

1. In Gitea, open **Settings › Applications** (in older versions **User Settings › Applications**), find **Manage
   Access Tokens** and generate a new token. Give it the scopes to read your repositories, your issues and your
   notifications (`read:repository`, `read:issue`, `read:user` and `read:notification`, plus `read:organization` if you
   use organizations) and copy the token: Gitea shows it only once.
2. In **Settings › General › Gitea**, turn on **Connect Gitea**, paste the server's address (for example
   `https://gitea.example.com`) and the token, and save.
3. Add a **Gitea** widget (AI & code) to a page.

The address is the one you open Gitea in, with the scheme. A Gitea under a subfolder (`https://example.com/gitea`)
works as well.

## What it reads, and what reaches the phone

- Every 5 minutes, only while Gitea is on and a Gitea widget is on an enabled page, the agent asks your server's Gitea
  API (v1): who you are, the open pull requests waiting for your review, your own open pull requests and the unread
  notifications. For the newest pull requests it asks for the CI state as well. One reading serves every phone.
- The token goes in the `Authorization` header, never in an address. It is write-only: the settings page never shows it
  again, and it never reaches the phone, the log or an error message. Redirects are not followed, so the token only
  reaches the server you named.
- The phone gets, for each pull request: the repository's name, its number, its title, its author, whether it is a
  draft, its CI state and when it changed. The unread notifications' titles come only with the widget's own option on.
  Never the server's address, the token, a branch name or a link.
- After Gitea refuses the token, the pull requests are cleared and nothing is asked again until you change the token.

## Widget options

- **List the unread notifications** (off by default): the titles of the newest unread notifications also reach the
  phone. They can name a private repository, which is why this is off by default.

## Turning it off

Turn off **Connect Gitea**, clear the token, or remove the widget. The previous token stays in `config.json.bak` until
the next save, so to retire a token, delete it in Gitea too.
