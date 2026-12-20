#!/bin/bash
# Regenerates the block pack and compiles it with the Mod SDK's command-line builder (through the
# folder links in Block/sdk-links). Output: Block/FloraController/Content. Log: Block/build.log
cd "$(dirname "$0")"; HERE=$(cygpath -w "$PWD")
bash make-block.sh || exit 1
(cd Block/sdk-links/Game2 && ./VRage.ContentPipeline.Builder.exe -p "$HERE\\Block\\FloraController\\FloraController.vrgproj") > Block/build.log 2>&1
echo "builder exit code $?"
(cd Block/sdk-links/Game2 && ./VRage.ContentPipeline.Builder.exe --generateCaches -p "$HERE\\Block\\FloraController\\FloraController.vrgproj") >> Block/build.log 2>&1
echo "index exit code $?"
grep -v "loose metafile" Block/build.log | cut -c1-400
# What the plugin ships: compiled content + project file, without paths from this PC.
rm -rf Block/pack; mkdir -p Block/pack/FloraController
cp -r Block/FloraController/Content Block/pack/FloraController/
# "DLC" not "Mod": the game writes every loaded "Mod" into each save and refuses the save without it.
sed -e 's/"Type": "Mod"/"Type": "DLC"/' -e 's/"ProjectDirectories": \[[^]]*\]/"ProjectDirectories": []/' Block/FloraController/FloraController.vrgproj > Block/pack/FloraController/FloraController.vrgproj
