# **2027.2.10**

## Fixed Bugs
* Linux auto-update now downloads the matching AppImage from the GitHub release and restarts into it instead of only opening the release page.

## Internal
* The Linux updater stores downloaded AppImages under the user's VRCNext updates directory and preserves executable permissions.

---

# **2027.2.8**

## Fixed Bugs
* Hardened the JavaScript-to-C# message boundary so VRChat account mutations require an active login.
* Invalid VRChat status keys, world/group IDs and oversized batch-invite requests are rejected before they reach the API.
* Avatar image uploads now validate the destination URL before sending bytes to the CDN.
* Added local HTTP security headers and a Content Security Policy to reduce the impact of frontend injection issues.
* Removed dynamic `eval()` from the Pins cache lookup.

## Changes

---

# **2027.2.7**

## Changes
* Added a **Date & Time Format** card to **Settings > Appearance**. Choose a custom date order / weekday / day / month / year / separator and a 12- or 24-hour time, or follow the Windows system format.
* Month names, weekdays and 12-hour markers are shown in the app's language.
* Launching VRCNext a second time now brings the running window to the front instead of just saying "already running".

## Fixed Bugs
* Fixed a bug where, on Linux, VRCNext would auto-launch Steam (and therefore SteamVR, if a headset was connected) right after startup whenever "Start if Steam is open" was on, even when the user never touched the relay tool. Steam now only launches after you explicitly start the tool, and it is skipped entirely when Steam (or SteamVR) is already running.

## Internal
* The in-app updater now checks the fork's own release feed instead of the original repo's.
* Fixed the Windows build step in the release workflow.

---

# **2027.2.6**

## Changes
* Added a **Store** tab to world and group details that shows the items for sale with their prices.
* Startup apps moved from **Settings** to the new **Autostarts** tool in **Tools > Automation** and the sidebar.
* Each autostart app now has its own name, mode (Desktop, VR or both) and launch delay.
* Each autostart app can start every time or only if it is not running yet.
* Each autostart app can keep running or close when VRChat closes.
* **Stop VRCNext tools when VRChat closes** is now in **Autostarts** and only affects VRCNext tools.
* Your existing startup apps are moved to **Autostarts** automatically.
* You can now set content tags like Sexually Suggestive or Graphic Violence on your own avatars in the avatar details.
* Added **Bulk Content Tag** to the edit mode in **Avatars** to set content tags on several avatars at once.
* Enabled **Space Walk** on Linux.

## Fixed Bugs
* Fixed Hypetrain Reward notifications showing an untranslated type name in the **Timeline**.
* Fixed **Interacted the most with** on your own profile showing fewer encounters than you really had.
* Fixed **Most Visited Worlds** on your own profile showing fewer visits than you really had.
* Fixed **Time Spent** showing fewer joins and less time for groups than the timeline. Groups now count all visits, including older ones.
* Fixed **FrameShot** freezing during GIF and video recording, with the frame staying red or orange.
* Fixed **FrameShot** photos, GIFs and videos taking minutes to appear.
* Fixed the whole app becoming slow after a **FrameShot** error.
* **FrameShot** now recovers on its own after a graphics error instead of needing a restart.
* Fixed GIF and video recording switching on and off when both buttons are pressed together.
* Photos from **FrameShot** are saved faster.
