# S3 measurement (WStation 3.0)

Measures the observation store and the loader on the target NAS (time and peak memory), with generated data only: no network, no real data.
It writes only to `munka_s3proba` next to the script and deletes it at the end. See the S3 gate in [docs/dev/PLAN-3.0.md](../../docs/dev/PLAN-3.0.md).

```
dotnet publish -c Release -r linux-arm64 -o out/s3/program
git checkout ../../src/WStation.Core/packages.lock.json   # the publish adds the linux target to the lock file
```

Copy `proba.sh` (LF line endings) next to the `program` folder, upload both to the NAS and run `sh <folder>/proba.sh` from the DSM Task
Scheduler as a normal user. The result is `eredmeny_s3.txt` in the same folder.
