<p align="center"><img src="icon.svg" width="128" height="128" alt="Atmosphere Sync logo: a warm planet with one ring on a night-blue tile"></p>

# Atmosphere Sync for Jellyfin

Share what you watch and hear in Jellyfin on your Atmosphere account, the one you use for Bluesky, Eurosky, [PopFeed](https://popfeed.social), [teal.fm](https://teal.fm) or [BookHive](https://bookhive.buzz). Each person on your Jellyfin server connects their own account once. After that it runs by itself: finish a movie, or the last episode of a season, and it shows up in PopFeed with poster art and credits. Play a song and it shows up on teal.fm. Listen to an audiobook and BookHive shows you reading it.

Formerly **Jellyfin2PopFeed**. Version 2.0 is an in-place update of the same plugin.

*Vibe-coded with ❤️*

## Features

- **Sign in with your Atmosphere account** - a normal sign-in on your own server (OAuth). Jellyfin never sees your password. An app password still works for servers that are only on a home network
- **One account per Jellyfin user** - everybody on the server syncs to their own account
- **Movies** - finish a movie (90%+) and it goes to your PopFeed diary and Watched Movies list. Watch it again another day and it is logged again as a rewatch
- **TV shows** - every episode you finish goes to your PopFeed diary and is ticked off on the show, like the PopFeed app does it; watch it again and it is logged as a rewatch. Starting a show adds it to Currently Watching; finishing the last episode of a season moves it to Watched Shows (season-aware via TMDb, won't move on an unaired episode). Moves keep the episodes already ticked off
- **Watchlists** - Movie and Show Watchlist entries are removed once you start watching. Switch on *Watchlist* on your Connect page and every movie and show in Jellyfin you have not seen goes on your PopFeed watchlist, and comes off once you watch it or it leaves Jellyfin. What you add in PopFeed yourself is never touched, and what you take off stays off
- **Ratings and reviews** - give stars (halves too) on a movie or show page in Jellyfin, and write a review there if you like. Switch on *Ratings and reviews* on your Connect page and they go to PopFeed, where anyone can see them. Off by default; without it the stars stay in Jellyfin
- **PopFeed score** - what everybody on PopFeed thinks of a title, next to the other scores on its page, with the number of ratings. Nothing is shown when nobody rated it yet
- **Never double-posts** - checks existing records by TMDb ID first
- **Keeps trying** - a movie watch that cannot be posted (server down) is queued and retried with the real watch time
- **Stays connected** - sessions are renewed in the background, so you do not have to sign in again
- **TMDb art and credits** - posters, backdrops, director or network
- **Music** - songs go to [teal.fm](https://teal.fm) once you have heard half of them (up to 4 minutes; short songs all the way), teal.fm's own rule. While you listen, teal.fm shows what is playing. Each user can switch music or now playing off. Failed plays are queued and retried
- **Audiobooks** - 5 minutes into a book it shows as reading on [BookHive](https://bookhive.buzz), with your progress each time you stop, and as finished at 95%. A book you already have in BookHive is updated, not added twice, and your stars, review and lists stay. Each user can switch it off. Needs a Jellyfin library of type Books. Books BookHive cannot find are skipped, and you see that in your activity

## What gets created

**Audiobooks:** one `buzz.bookhive.book` per book (BookHive's catalog id, title, authors, status reading or finished, start and finish dates, percent heard), updated in place.

**Music:** one `fm.teal.feed.play` per song heard (track, artists, album, length, MusicBrainz IDs when Jellyfin has them, start time), and `fm.teal.actor.status` for now playing. The records name Jellyfin (`https://jellyfin.org`) as the music service; your server's address is never published.

**Movies:** each viewing is one `social.popfeed.feed.log` record (date watched, `isRevisit` for a rewatch), the way the PopFeed app writes it. The first viewing also adds the movie to Watched Movies, with `sourceLogUri` pointing at that log. Finishing a movie again within 12 hours counts as the same viewing, unless you started it again from the beginning (then it is a rewatch, also on the same day). The same goes for episodes. A movie added to Watched Movies has no `completedAt`, because PopFeed's diary would show it a second time next to the log.

**TV episodes:** each finished episode is one `social.popfeed.feed.log` record (`creativeWorkType: tv_episode`, with the episode's TMDb id, season and episode number and the series' TMDb id, `isRevisit` for a rewatch). The episode is also added to `watchedEpisodes` on the show's list item, which then points at the log with `sourceLogUri`. That update only goes through if nobody changed the item in between (`swapRecord`); if the PopFeed app did, the plugin reads it again and adds the episode to that. Failed episodes are queued and retried, like movies.

**Episodes you watched before 2.3:** run Dashboard > Scheduled Tasks > Atmosphere Sync > *Fill in watched TV episodes on PopFeed* once. For the shows already in your PopFeed TV lists, it ticks off every episode Jellyfin marks as played. It only adds: no diary entries (the real dates are not known), no new shows, nothing removed. It is safe to run again.

**Watchlist (2.4, off until you switch it on):** one `social.popfeed.feed.listItem` in Movie Watchlist or Show Watchlist per unseen movie or show in your Jellyfin library, shaped like the PopFeed app's own (TMDb poster URL, director or network, release date; `addedAt` is when it entered Jellyfin, so new arrivals come first). Unseen means not in Watched Movies, Watched Shows or Currently Watching, and not marked played in Jellyfin (a show with any played episode counts as seen). It runs when you switch it on, 15 minutes after movies or shows are added to or removed from Jellyfin, and every night (Dashboard > Scheduled Tasks > Atmosphere Sync > *Sync PopFeed watchlists with the library*). A big library is filled 400 items a night, to stay far below your server's write limit. The plugin keeps a list of what it added (`watchlist.json`) and only ever removes those.

**Ratings and reviews (off until you switch it on):** the stars are Jellyfin's own user rating (0-10), so a rating set by another app counts too. Like the PopFeed app does it, they go on `rating` of your newest `social.popfeed.feed.log` for that title. Without a diary entry they become a `social.popfeed.feed.review` without text. A review you write is one `social.popfeed.feed.review`, linked with the diary entry both ways. A title never gets a second review from Jellyfin: an existing one, from the PopFeed app too, is changed. Clearing the stars never deletes your words. The favourite heart and thumbs up are not ratings and are not sent. Ratings from before you switched it on stay in Jellyfin, until you press **Put on PopFeed** next to them. More than 10 ratings in a minute from outside the page are an import or a script, and stay in Jellyfin too. If you connected before this version, click **Connect** once more to allow reviews; everything else keeps working without it.

The stars are added to the web page as Jellyfin serves it; none of its files are changed. They show in browsers and in apps that load that page from your server, such as the official Android and iOS apps. Apps with their own screens (Swiftfin, Android TV, Samsung TV) do not show them. An admin can switch them off on the plugin page.

**The PopFeed score**, next to the PopFeed logo, is the average of all ratings on PopFeed, in Jellyfin's 0-10 scale. Your server asks PopFeed for it with only the TMDb number of the title, nothing about you, and keeps the answer for 6 hours. When PopFeed does not answer, there is just no score. An admin can switch it off.

### Together with other rating plugins

Use one plugin for giving stars. Nothing breaks with two, but you see two sets of controls.

- **User Rating:** works. Both use the same Jellyfin rating, so a rating given in one counts in the other (after a reload). Its IMDb import stays in Jellyfin.
- **Jellyfin Enhanced:** works. Its own user reviews are separate and do not go to PopFeed, also not with *Mirror review ratings to Jellyfin* on.
- **Watchlists that use likes, such as KefinTweaks:** better not together with stars. Jellyfin keeps a like and a rating in the same place, so adding a title to such a watchlist sets its stars to 5, and taking it off changes them again. Seven points (3.5 stars) or more also counts as a like. What is on PopFeed stays right, but the stars you see in Jellyfin do not. Switch off either that watchlist or *Stars on movie and show pages*.

**Movies and TV:** for each movie or show, one `social.popfeed.feed.listItem` record on your own account:

| Field | Example |
|-------|---------|
| identifiers.tmdbId | "980431" |
| creativeWorkType | "movie" |
| title | "Avatar Aang: The Last Airbender" |
| listType | "watched_movies" |
| posterUrl | https://image.tmdb.org/t/p/original/....jpg |
| mainCredit | "Matt Shakman" |
| mainCreditRole | "director" (TV: "network") |
| genres | ["Science Fiction", "Adventure"] |
| releaseDate | "2025-07-22T00:00:00.000Z" |
| addedAt | 2026-08-21T23:50:10Z |
| watchedEpisodes (TV) | [{"tmdbId": "9001", "seasonNumber": 1, "episodeNumber": 1}] |
| sourceLogUri | at://did:plc:.../social.popfeed.feed.log/3n47... |

The record shows up in your PopFeed lists. Tested 2026-11-30: a record written straight to your account does not create a "marked as watched" entry in PopFeed Activity, even with `completedAt`. PopFeed seems to create those entries only when its own server writes the record.

## Installation

Needs **Jellyfin 12**. Jellyfin 10.11 servers stay on Jellyfin2PopFeed 1.3.

1. In Jellyfin, go to **Dashboard > Plugins > Repositories**
2. Click **+** and add this URL:
   ```
   https://raw.githubusercontent.com/didiermortier/jellyfin-plugin-atmosphere-sync/main/manifest.json
   ```
   Added the old `jellyfin2popfeed-plugin` address before? It keeps working (GitHub forwards it), but you can swap it for this one.
3. Go to **Catalog**, find **Atmosphere Sync**, click **Install**
4. Restart Jellyfin

## Setup

**Server admin, once:**

1. Go to **Dashboard > Plugins > Atmosphere Sync**
2. Check the **public address** of your server, for example `https://media.example.com`. It must be https without a port, and reachable from the internet: Atmosphere servers send people back to it after they sign in. Leave it empty if your server is only on your home network; people then connect with an app password
3. Optional: a **TMDb API key** for posters and credits (free at [themoviedb.org/settings/api](https://www.themoviedb.org/settings/api))
4. Click **Save** at the bottom of the page. The page checks that the address works
5. Send the **Connect link** to the people on your server

**Everybody, once:**

1. Open the Connect link (`https://your-server/AtmosphereSync/Connect`) and sign in to Jellyfin if asked
2. Type your handle, for example `alice.bsky.social`, and click **Connect**
3. Approve on your own Atmosphere server. That is it

If you have never opened PopFeed, open [popfeed.social](https://popfeed.social) once so it creates your lists.

**Updating from Jellyfin2PopFeed 1.x:** your settings and the account move over by themselves. The old account goes to the first administrator and keeps working with its app password. Click **Manage your account** and **Connect** once to switch it to the normal sign-in.

## Troubleshooting

**"Error processing request" after update:**
Clear the plugin cache and reinstall:
```bash
sudo systemctl stop jellyfin
sudo rm -rf /var/lib/jellyfin/plugins/AtmosphereSync*/
sudo systemctl start jellyfin
```
Then re-add the repository URL and install again.

**The Connect button is missing:** the server has no working public https address. Set it on the admin page, or use an app password.

**"Connection ended":** the account was signed out on the Atmosphere server, or not used for months. Open the Connect page and click **Connect** again. Nothing already posted is lost.

**Poster images not showing:** make sure the TMDb API key is valid.

## How It Works

Movies and TV:

1. A playback session ends in Jellyfin
2. For a movie, the plugin checks it was watched to **90%+** (Jellyfin's own resume threshold). For a TV show, starting it adds it to Currently Watching; finishing the last episode of a season moves it to Watched Shows
3. For each user in the session who has connected an account, it looks up the item (title, year, TMDb ID, genres) and, with a TMDb key, the poster, IMDb ID and director or network
4. It checks that user's account for a record with the same TMDb ID
5. If there is none, it creates a `social.popfeed.feed.listItem`; if the item was on a watchlist, that entry is removed

Music: when a song starts, the plugin sets your teal.fm now playing, which ends by itself shortly after the song would. When it stops, it checks how long you listened. Heard enough, it writes a play with the time you started it. About 20 seconds after the last song, now playing is cleared. Audiobooks are not sent to teal.fm.

Audiobooks: when you stop listening, the plugin works out how far in you are. Past 5 minutes it looks the book up in BookHive's public catalog (by ISBN when Jellyfin has one, otherwise title and author), finds your own record of that book or makes one, and sets reading and the percent. At 95% it sets finished. A book marked finished is left alone after that. If your server cannot be reached, the progress is kept and sent later.

## Building from Source

```bash
# Install the .NET 10 SDK, then:
git clone https://github.com/didiermortier/jellyfin-plugin-atmosphere-sync.git
cd jellyfin-plugin-atmosphere-sync
dotnet build Jellyfin.Plugin.AtmosphereSync/Jellyfin.Plugin.AtmosphereSync.csproj -c Release
```

## PopFeed Lexicon

Movies and TV shows go to the `social.popfeed.feed.listItem` collection, each movie or episode viewing to `social.popfeed.feed.log`, and reviews to `social.popfeed.feed.review`. For more details, see the [PopFeed Community repo](https://github.com/Popfeed-Social/Popfeed-Community/tree/main/lexicons).

## Roadmap

- [x] Movie support -- Watched Movies list (no Activity entry, see above)
- [x] TV show support -- Currently Watching / Watched Shows, per-season
- [x] Movie & TV show watchlists with auto-removal
- [x] Watchlist filled from the unseen part of the Jellyfin library (2.4)
- [x] Poster image upload via TMDb API (CDN url + PDS blob)
- [x] Director/network/creator credit from TMDb
- [x] Duplicate detection by TMDb ID
- [x] Dashboard settings with persistent config
- [x] Sign in with OAuth, one account per Jellyfin user (2.0)
- [x] Retry queue for movie watches (1.3)
- [x] Movie rewatches as their own diary entries
- [x] TV episodes as their own diary entries
- [x] Music to teal.fm, with now playing (2.1)
- [x] Audiobooks to BookHive (2.2)
- [x] Stars and reviews for movies and shows, to PopFeed
- [ ] Stars and reviews for audiobooks, to BookHive
- [ ] E-books read in Jellyfin
- [x] Retry queue for TV episodes
- [ ] Customizable log text

## Version History

| Version | Changes |
|---------|---------|
| 2.5.0 | Stars (halves too) and reviews on movie and show pages in Jellyfin. Switch on *Ratings and reviews* on your Connect page and they go to PopFeed; off by default, because anyone can see them there. The pages also show the PopFeed score, next to the other scores. An admin can switch both off. If you signed in with OAuth, click **Connect** once more before sharing ratings; everything else keeps working without it. |
| 2.4.2 | Settings page: the Save button is now at the bottom and saves the whole page, so the public address is not left unsaved by mistake. |
| 2.4.1 | New logo (a planet with one ring), also on the settings page and the Connect page. The GitHub repository is now `jellyfin-plugin-atmosphere-sync`; the old address forwards. |
| 2.4.0 | Watchlist from your library: switch on *Watchlist* on your Connect page and the movies and shows in Jellyfin you have not seen go on your PopFeed watchlists, and come off once watched or deleted. Your own watchlist entries are never touched. Off by default. The first 2.x release: 2.0 to 2.3 below were not published on their own, so 2.4.0 brings all of them. Anyone who connected with a 2.x test build should click **Connect** once more, so the diary entries of 2.3 are allowed on every server. |
| 2.3.0 | PopFeed diary: every movie and TV episode you finish is a diary entry, and watching again counts as a rewatch. Episodes are ticked off on the show, like in the PopFeed app. A scheduled task (Atmosphere Sync > Fill in watched TV episodes on PopFeed, run by hand) ticks off the episodes you watched before. New list items use PopFeed's own date and credit formats. No new sign-in needed. |
| 2.2.0 | Audiobooks to BookHive: reading after 5 minutes with your progress, finished at 95%. Existing BookHive books are updated, not duplicated. On by default, a switch per user. No new sign-in needed. |
| 2.1.0 | Music to teal.fm: plays once you have heard half a song (up to 4 minutes), now playing while you listen. Both on by default, switches per user on the Connect page. Failed plays are retried. No new sign-in needed. |
| 2.0.0 | Renamed to Atmosphere Sync. Sign in with your Atmosphere account (OAuth), one account per Jellyfin user, new admin page and a Connect page for every user, sessions renewed in the background. Needs Jellyfin 12. 1.x settings and the queue move over by themselves. |
| 1.3.0 | A movie watch that cannot be posted (PDS down, login expired) is kept in a small queue file and retried every few minutes, with the real watch time. It waits up to 14 days. Movies only. TV shows are not queued yet. |
| 1.2.3 | Watched movies and finished shows now carry `completedAt`, the way the PopFeed app writes them. This fills the PopFeed Diary date. It does not create "marked as watched" entries in PopFeed Activity: those need PopFeed's own server to write the record. |
| 1.2.2 | Plugin settings routes now need an admin account. Duplicate checks accept ids stored as JSON numbers (a record from another tool no longer stops a post). Test Connection refreshes an expired token instead of reporting a false failure. |
| 1.2.1 | Dedup and list discovery read every page of records, not only the newest 100. Partial list discovery keeps what it found. Settings saves the TV auto-log flag. Disconnect clears the password and cached lists. |
| 1.2.0 | TV show support, movie & show watchlists, 5-list discovery with status panel, poster blob upload. |
| 1.1.1 | Auto-refresh expired AT Protocol token. |
| 1.1.0 | Final stable release. Removed review record (listItem only). 90% threshold. |
| 1.0.9 | Activity fix, thumbnail, threshold 95% -> 90% |
| 1.0.8 | Activity feed fix (listItem + review) |
| 1.0.7 | Full rewrite: listItem-based, TMDb API Key, auto-discover list |
| 1.0.6 | Review-based logging |
| 1.0.5 | Config persistence fix, renamed to one word |
| 1.0.4 - 1.0.2 | Initial releases |

## License

GPL-3.0 -- Because Jellyfin plugins link against GPLv3 code. The PopFeed logo belongs to PopFeed and is only used to point to it.