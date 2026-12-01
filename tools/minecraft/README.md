# Minecraft metadata watch

The [launch signature table](../../catalog/minecraft-java.json) maps client entry points and launcher options to Minecraft Java Edition. Both SDK editions embed the table. The Windows monitor reads it locally when Minecraft Java detection is enabled.

Run `python3 -B tools/minecraft/watch_sources.py` from the repository root to compare the table with public client metadata. The watch checks Mojang's release and snapshot, the newest published Forge client profile, NeoForge's highest numbered stable build and Maven release, the Fabric and Quilt profiles for their newest supported stable game versions, and the Prism Launcher and MultiMC client entry points. Forge and NeoForge archives are opened only to read `version.json`; their code is never executed.

The [GitHub Actions workflow](../../.github/workflows/minecraft-metadata-watch.yml) runs daily and can be dispatched manually. The job summary lists the version, entry point, any client launch selector, and the result for each source. An unavailable source or an unmatched signature fails the job for review. The checker uses public, read-only requests and makes no changes to the table.

When reviewing a new signature, distinguish client entry points from server entry points. Generic bootstrap classes require an explicit client launch selector. Avoid entries keyed only to a Java executable, a mod, or a modpack.
