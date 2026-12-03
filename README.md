# Fallout 14

Fallout 14 is a Fallout roleplay server for [Space Station 14](https://spacestation14.com). Medium roleplay,
English, set in the Fallout setting of 2296.

This repo is the game code. It started from the
[Misfits: Nuclear Wasteland](https://github.com/Misfit-Sanctuary/nuclear-14) codebase, which itself comes from
[Nuclear 14](https://github.com/Vault-Overseers/nuclear-14), and is built on the
[RobustToolbox](https://github.com/space-wizards/RobustToolbox) engine.

## Fan project, non-profit

Fallout 14 is an unofficial, non-profit fan project. It is not affiliated with, endorsed by, or connected to
Bethesda Softworks, ZeniMax Media or Microsoft. Fallout and the related names, logos and marks are trademarks of
Bethesda Softworks LLC, and all rights to them stay with their owners.

We don't make money from it in any way:

- The game is free to play, and always will be.
- We don't accept donations, run a Patreon, or take payment of any kind.
- There are no paid perks, ranks, items or cosmetics, in game or on the Discord.
- We don't sell merchandise.

Everything here is made by volunteers in their own time. If you hold rights to something in this repo and want it
changed or removed, contact us however suits you best: on the Discord, through an issue on this repo, or any
other way you prefer. We'll deal with it quickly.

## Links

- Play: `ss14://play.fallout14.com` (paste it into the Space Station 14 launcher's direct connect)
- Discord: https://discord.gg/Fes5n9hUes
- Wiki: https://wiki.fallout14.com
- Website: https://www.fallout14.com

Bug reports and suggestions go in the Discord. Pull requests are welcome, talk to us in the Discord first if it's
anything big.

## Building it yourself

You need:

- [Git](https://git-scm.com)
- [.NET SDK 10](https://dotnet.microsoft.com/download)

```sh
git clone https://github.com/fallout14/fallout14.git
cd fallout14
git submodule update --init --recursive
```

Then build and start a local server and client.

Windows:

```bat
Scripts\bat\buildAllDebug.bat
Scripts\bat\runQuickAll.bat
```

Linux:

```sh
Scripts/sh/buildAllDebug.sh
Scripts/sh/runQuickAll.sh
```

The client connects to your local server on its own. macOS should work like Linux but nobody has tested it.

If you'd rather work in an IDE, open `SpaceStation14.slnx` in Rider or Visual Studio, build, and run
`Content.Server` and then `Content.Client`.

## Where things are

- `Content.Server`, `Content.Client`, `Content.Shared`: the game code
- `Resources/Prototypes`: entities, items, recipes, jobs and the rest of the game data
- `Resources/Textures`: sprites
- `Resources/Maps`: maps
- `_Misfits`, `_Nuclear14` and the other underscore folders: code and content from each fork we build on. Keep new work in folders
  like these so merging from upstream stays painless. All future specific fallout14 content will go into an `_f14` relevant folder.

## License

Code is AGPLv3 unless a file says otherwise, some of it is MIT from upstream. Assets carry their own licenses,
check the `meta.json` next to them. Details are in [LEGAL.md](LEGAL.md).
