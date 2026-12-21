#!/bin/bash
# Generates the Flora Controller block pack source (Block/FloraController) from the Mod SDK's
# Remote Controller model and Control Panel definitions. Every asset gets its OWN id, so the block
# stays separate from Keen's Remote Controller when that is released. Ids are fixed in block-ids.txt:
# NEVER delete that file - saved worlds refer to the block by these ids.
set -e
cd "$(dirname "$0")"
SDK="/e/games/steam/steamapps/common/Space Engineers 2 - Mod SDK/GameData/Vanilla/Assets"
OUT="Block/FloraController"; A="$OUT/Assets"; D="$A/FloraController"; IDS="$PWD/block-ids.txt"
rm -rf "$OUT"; mkdir -p "$D"; touch "$IDS"
cp -r "$SDK/Blocks/RemoteController/50/." "$D/"
for f in "$SDK"/Blocks/ControlPanel/25/*.partialdef; do b=$(basename "$f"); cp "$f" "$D/FloraController${b#ControlPanel25}"; done
cp "$SDK/Blocks/Timer/50/Timer50RecipeDefinition.def" "$D/FloraController_Recipe.def"
cp "$SDK/UI/Screens/GScreen/Automation/Inputs/ControlPanel/ControlPanelBlockKindDefinition.def" "$D/FloraController_BlockKind.def"
cp "$SDK/UI/Screens/GScreen/Automation/Inputs/ControlPanelBlockGroup.def" "$D/FloraController_BlockGroup.def"
cp "$SDK/BlockMaterials/EmissiveGreen.def" "$D/FloraController_Light.def"
cp "$SDK/BlockMaterials/EmissiveGreen/EmissiveGreen_cm.comptex" "$D/FloraController_Light_cm.comptex"
cp "$SDK/BlockMaterials/EmissiveGreen/EmissiveGreen_add.comptex" "$D/FloraController_Light_add.comptex"
rm -f "$D/FloraController_CubeBlockRecipeDefinition.partialdef" "$D"/RemoteController50_800.png*
cp Block/light_albedo.png "$D/FloraController_Light_albedo.png"; cp Block/light_emissive.png "$D/FloraController_Light_emissive.png"
find "$D" -depth -name '*RemoteController50*' | while read -r f; do mv "$f" "$(dirname "$f")/$(basename "$f" | sed 's/RemoteController50/FloraController/')"; done

cp Block/icon.png "$D/FloraController_Icon.png"
# the first (2048 px, plain) source of the light texture becomes a constant, so ours can be small
perl -0pi -e 's/CompositeTexturePresetModel\+SourceTexture",\s*"Texture": "\{G\}43770c23[^"]*"/CompositeTexturePresetModel+SourceConstantValue",\n          "ConstantValue": 1/' "$D/FloraController_Light_add.comptex"
# old id -> new id, for everything we copied
{ find "$D" -name '*.meta' -exec grep -hoP '"AssetID": "\K[0-9a-f-]{36}' {} + ;
  find "$D" -maxdepth 1 -name '*def' -exec grep -hoP '"Guid": "\K[0-9a-f-]{36}' {} + ;
  echo 35c041c2-d0bb-4478-9bad-afa35c0c5b10; echo 34aa90b9-6a2a-4d34-b372-05abd8c148f5; echo a19ce6a6-6750-40ab-8131-97fb55710dde; echo 1c2fda09-96c4-4fe3-924d-59dce815955f; echo project; echo assets; echo folder; } | sort -u | while read -r old; do
  grep -q "^$old " "$IDS" || echo "$old $(powershell -NoProfile -Command '[guid]::NewGuid().ToString()' | tr -d '\r')" >> "$IDS"; done
new() { grep "^$1 " "$IDS" | cut -d' ' -f2; }
awk '$1 ~ /-/ {print "s/"$1"/"$2"/g"}' "$IDS" > /tmp/ids.sed
echo 's/RemoteController50/FloraController/g' >> /tmp/ids.sed
find "$D" -type f \( -name '*def' -o -name '*.meta' -o -name '*.model' -o -name '*.comptex' -o -name '*.gltf' \) -exec sed -i -f /tmp/ids.sed {} +
# the far-view mesh names its material itself, so that name must stay as it is in the mesh (else: pink)
find "$D/Models" -name '*.model' -exec sed -i 's/"FloraController_LastLOD"/"RemoteController50_LastLOD"/g' {} +
# recipe / models / icon / names (Density and RecipeEfficiency must stay: without them no world loads)
R=$(new 6e3ac5b6-0b6a-41c8-b7c0-8743ae3aded8)
F="$D/FloraController_FunctionalBlockDefinition.partialdef"
perl -0pi -e "s/\"Name\": \"ControlPanel\"/\"Name\": \"Flora Controller\"/; s/\\{G\\}f91324dd-4566-4ec9-a0e1-88a9e4a0322c/{G}$(new a46903ec-b7ba-4c06-b513-e93cf3474eac)/; s/\"MountPointGeneratorSettings\": \\{.*?\\},\\s*//s; s/\"Recipe\": \"[^\"]*\"/\"Recipe\": \"$R\"/" "$F"
perl -0pi -e 's/"Name": "ControlPanel"/"Name": "Flora Controller"/; s/"ControlPanelDesc"/"Removes Solid flora (trees, plants, rocks, boulders) and Soft flora (bushes, ferns, flowers and tall grass) from your structure or a terrain area up to 125 m. The range is adjustable and can be reduced, or the block turned off or removed, to return the flora to the area (after you save and reload). Needs the Flora Controller plugin."/; s/"Order": 0/"Order": 5/' "$D/FloraController_BlockKind.def" "$D/FloraController_BlockGroup.def"
# the Control Panel tells the game to keep it out of the terminal list; ours must be listed, or its settings cannot be reached
perl -0pi -e 's/\{\s*"\$Key": "NO_TERMINAL_FUNCTIONAL",\s*"\$Value": "[^"]*"\s*\},?\s*//' "$D"/FloraController_{Client,Server}Composition.partialdef
! grep -l NO_TERMINAL "$D"/*def || { echo "NO_TERMINAL still present"; exit 1; }
# clickable box slightly larger than the block: any side opens the terminal
M="$D/FloraController_BlockModelDefinition.partialdef"
FULL=$(new f86ac389-02c4-49c4-81a1-aaf0c2fed05b); 
cat > /tmp/model.pl <<'P'
undef $/; $_=<STDIN>; my($full,$frac,$dam)=@ARGV;
s/"Position": \{\s*"X": 0,\s*"Y": 0,\s*"Z": 0\.\d+\s*\}/"Position": {"X": 0.125, "Y": 0.125, "Z": 0.125}/g;
s/"Scale": \{\s*"X": 0\.15,\s*"Y": 0\.25,\s*"Z": 0\.025\s*\}/"Scale": {"X": 0.52, "Y": 0.52, "Z": 0.52}/;
s/"Scale": \{\s*"X": 0\.1,\s*"Y": 0\.1,\s*"Z": 0\.1\s*\}/"Scale": {"X": 0.5, "Y": 0.5, "Z": 0.5}/;
s/"HighlightSection": \{\s*"Id": "TerminalFront"\s*\}/"HighlightSection": null/;
s/"Model": "\{G\}80b3e664[^"]*"/"Model": "{G}$full"/; s/"FractureModel": "[^"]*"/"FractureModel": "{G}$frac"/; s/"DamagedModel": "[^"]*"/"DamagedModel": "{G}$dam"/;
s/"BuildProgressModels": \[.*\]\s*(\},\s*"DefinitionType")/"BuildProgressModels": [{"Key":"0b7a3c5e-5d0c-4a44-9d0a-6f1f5c1e7a01","Value":{"BuildRatioLowerBound":0,"Model":"{G}$frac","PartChanges":{"_data":[]}}},{"Key":"0b7a3c5e-5d0c-4a44-9d0a-6f1f5c1e7a02","Value":{"BuildRatioLowerBound":1,"Model":"{G}$full","PartChanges":{"_data":[]}}}]$1/s;
print;
P
id() { grep -oP '"AssetID": "\K[0-9a-f-]{36}' "$D/Models/$1.model.meta"; }
perl /tmp/model.pl "$(id NonFractured/FloraController)" "$(id Fractured/FloraController_Fractured)" "$(id Deformed/FloraController_Deformed)" < "$M" > /tmp/m.def && cp /tmp/m.def "$M"
# files without a .meta get a minimal one (the builder keeps the id and fills in the rest)
meta() { cat > "$1.meta" <<J
{
  "\$Bundles": { "System.Runtime": "1.0.0.0", "VRage": "2.3.0.1331" },
  "\$Type": "VRage:Keen.VRage.ContentPipeline.Metafiles.MetaData",
  "\$Value": { "AssetID": "$2", "InternalItems": [${3}] }
}
J
}
meta "$A" "$(new assets)" '{ "$Type": "VRage:Keen.VRage.ContentPipeline.Definitions.DefinitionSetItem", "DefinitionSetName": "World" }'; meta "$D" "$(new folder)"
for f in "$D"/*def; do meta "$f" "$(grep -oP -m1 '"Guid": "\K[0-9a-f-]{36}' "$f")"; done
meta "$D/FloraController_Light_cm.comptex" "$(new 35c041c2-d0bb-4478-9bad-afa35c0c5b10)"
meta "$D/FloraController_Light_add.comptex" "$(new a19ce6a6-6750-40ab-8131-97fb55710dde)"
meta "$D/FloraController_Light_albedo.png" "$(new 34aa90b9-6a2a-4d34-b372-05abd8c148f5)"
meta "$D/FloraController_Light_emissive.png" "$(new 1c2fda09-96c4-4fe3-924d-59dce815955f)"
cat > "$OUT/FloraController.vrgproj" <<J
{
  "\$Bundles": { "System.Runtime": "1.0.0.0", "VRage": "1.5.0.3085" },
  "\$Type": "VRage:Keen.VRage.Core.Project.VRageProjectData",
  "\$Value": {
    "Name": "FloraController", "Version": null, "Type": "Mod",
    "ProjectID": { "Guid": "$(new project)", "ModId": null, "ServiceId": "" },
    "ModSetup": null,
    "ProjectDependencies": [ { "Guid": "56dacb76-e25e-468a-9432-21964a9a0569", "ModId": null, "ServiceId": "" } ],
    "ProjectDirectories": [ "H:\\\\SE2-Prototype\\\\SE2FloraController\\\\Block\\\\sdk-links\\\\GameData" ],
    "UsedBuildStream": "", "DefinitionSetNames": [ "World" ],
    "GameExecutable": "SpaceEngineers2.exe", "GameExecutableSearchPaths": [],
    "ReferencedAssemblies": [], "ReferencedAssembliesSearchPaths": [],
    "EditorExtensionAssemblies": [], "EditorExtensionAssembliesSearchPaths": [],
    "SkipContentMounting": false, "EnableIgnoreProcessingErrorFlags": false
  }
}
J
echo "left over vanilla block ids:"; grep -rlE "a9490dcd|6ac300f9|af31ed88|f689ccc5|f86ac389" "$OUT" || echo none
