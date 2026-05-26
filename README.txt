# Start a new world
mkdir -p ~/.config/vs-worlds/bend/{Mods,Heightmaps,ModConfig/IWantRealisticWorlds}

# Symlink shared assets so you don't duplicate them
ln -sf ~/.config/vs-worlds/portland/Mods/* ~/.config/vs-worlds/bend/Mods/

# Generate a Bend heightmap into the new dir
VINTAGE_STORY_DATA=~/.config/vs-worlds/bend \
  pipeline/.venv/bin/python pipeline/build_heightmap.py \
    --bbox 43.95,-121.45,44.12,-121.20 --block-size 1 --vertical-block-size 1 \
    --source 3dep --name bend

# Run that world
./VintagestoryServer --dataPath ~/.config/vs-worlds/bend

