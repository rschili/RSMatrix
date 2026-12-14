# RSMatrix Desktop

My personal Matrix chat app built on the RSMatrix SDK and [Avalonia](https://avaloniaui.net). It's how I use Matrix every day.
Text only, no audio/video, other than that is it pretty complete, though the admin and management features have little real world testing yet.

![Chat with replies, reactions, a thread and code](images/desktop-chat.png)

![A thread opened next to the room](images/desktop-thread.png)

![Images, file attachments and reply preview card](images/desktop-dark.png)

![Settings](images/desktop-settings.png)

Encrypted rooms work once the device is verified from another device or with the recovery key. See [encryption](encryption.md) for what is supported. Signing in works with a password; servers that only allow signing in through the browser aren't supported yet (matrix.org uses OAuth).

## Running it

From the repository, with the .NET 11 SDK:

```sh
dotnet run --project src/RSMatrix.Desktop
```
