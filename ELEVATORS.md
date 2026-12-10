## Elevators (local preview)
1. In a saved room, open **Catalogue → Mods → Elevator**. Aim at a wide, empty wall and place it with the normal placement control.
2. Create a route and set the floor number. Leave the label empty to use the room's current name.
3. Open another room, place another Elevator from the catalogue, and **join** the same route. Add more stops the same way.
4. Left-click the elevator to pick a floor. Right-click it to edit the label, order or route name, or to remove the elevator.

One elevator per room per route. The arriving player is placed automatically on clear floor directly in front of the elevator, facing into the room. There's no separate landing item. With Smart Loader installed, its normal room-swap fade applies. If the landing is blocked or its wall was removed, the destination room uses its default spawn.

The frame sits at the wall and the animated doors slide behind the visual jambs. The wall still blocks movement. A wall whose mesh cannot be clipped keeps the existing surface-mounted style.

Routes are stored independently of BOXROOM's room saves. To use another sound, drop a short PCM WAV at `%USERPROFILE%/AppData/LocalLow/NestedLoop/BOXROOM/MultiRoom/Elevator.wav` and restart BOXROOM. If it isn't present, the local preview uses its bundled Foley.

Model: [Simple Elevator with Animation](https://sketchfab.com/3d-models/simple-elevator-with-animation-770488a2f94a453fb90a7445bda63cd0) by lhaegy.fu, [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). Adaptations: isolated the landing facade, rescaled it, changed the finish to satin steel, and reused the original sliding-door keyframes for the in-game sequence.

Local build: run `prepare_elevator_asset.py <source GLB> <output GLB>`, then build with `-p:ElevatorModel=<output GLB> -p:ElevatorFoley=<PCM WAV> -p:DeployToGame=false`. Door linking remains available when compiled without those optional resources.
