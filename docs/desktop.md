# RSMatrix Desktop

My personal Matrix chat app built on the RSMatrix SDK and [Avalonia](https://avaloniaui.net). It's how I use Matrix every day.

![Two accounts in the sidebar and a chat with a picture, a formatted list, reactions and a thread](images/desktop-chat.png)

![A second account with formatted messages and a Markdown draft](images/desktop-accounts.png)

![Appearance settings with themes and message layouts](images/desktop-settings.png)

## Running it

Download the binary from [GitHub Releases](https://github.com/rschili/RSMatrix/releases/latest) and run it, or build it yourself.

On startup, Desktop asks GitHub for the latest release and caches the result for 24 hours. You can turn off these checks in **App settings → Notifications**.

From the repository, with the .NET 11 SDK:

```sh
dotnet run --project src/RSMatrix.Desktop
```

## Features

I built RSMatrix for text chat, so I left voice and video calls out of scope.

- **Multiple accounts.** Keep several accounts connected in one window. Even if you join the same room with two accounts, each keeps its own read positions.
- **Messages.** Write in Markdown, mention people, edit messages, reply in threads and react with emoji or text. Share pictures and files, pin messages and search unencrypted rooms with `Ctrl+F`.
- **[End-to-end encryption](encryption.md).** Verify a new device with your recovery key or by comparing emoji with another device. You can also compare emoji with someone you chat with to verify each other.
- **Rooms and spaces.** Start a direct chat, browse public rooms on other servers or create your own rooms and spaces. You can manage invitations, join requests and permissions. I've had less opportunity to test the admin features in everyday use.
- **Appearance.** Choose between four themes and two message layouts, Comfortable and Classic. You can also pick a colour for someone's name in the member list.

## Design history

At first the app looked very much like a Discord or Element Web clone. You picked a space on the left to see its rooms. When I added support for multiple accounts, I put all their spaces and rooms in one tree. That made it easy to switch accounts, but the few rooms I wanted to keep an eye on could be quite far apart.

![The sidebar evolved from a space picker to a single tree for all accounts, then to separate Open rooms and Joined rooms for each account.](images/desktop-navigation-history.png)

The latest design is inspired by the vscode file explorer. Each account has a "Joined rooms" section which is pretty much like a workspace, it lists all the available rooms that the account has joined. And there are "Open rooms" at the top. When you open a room, it appears in that section until you close it.
The app does not keep a local cache like most other clients do. This works quite well, I've even used it in channels with 8000+ members. But to remain efficient it has to make some tradeoffs. The "Open rooms" list is the most honest representation of that design. The other joined rooms are basically zero cost and empty until something arrives.

A new message can bring a room straight back into **Open rooms**, even if you just closed it. To stop that, right-click the room and choose **Notifications → Mute**. **Mentions only** still lets ordinary messages reopen the room.

You can also favorite a room, which is a matrix concept. Favorites are by definition always open.
This works very well for my personal setup where I maintain multiple accounts, each in quite a few joined rooms, but each with just a few favorites that I watch closely. So usually I have the "Joined rooms" section collapsed and only focus on the open ones.

The member list, since the app has no persistent cache, only loads all members for rooms with 20 or less members. For larger ones it shows the users that are known. There is an explicit button to load all the remaining users, which can take a moment.

## Troubleshooting

### Blank browser page after creating an account

If the browser goes blank after you submit the registration form and RSMatrix keeps waiting, your account may already exist. We saw this on `continuwuity.rocks`. Select **Cancel** in RSMatrix, then try signing in with your new Matrix ID and password.

### Reports and logs

**App settings → Troubleshooting** counts unreadable events and invalid sync responses across all accounts since startup. You can inspect the last 10 reports.

The same page opens the log folder. Desktop appends to `desktop.log` across restarts and keeps up to four older files, about 2 MiB each. Review logs before sharing them.
