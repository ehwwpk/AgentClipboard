"""Executed by a separate factory-startup Blender process."""
import json
from pathlib import Path
import sys
import bpy

model, output = sys.argv[sys.argv.index("--") + 1:]
before = set(bpy.data.objects)
bpy.ops.wm.obj_import(filepath=model)
meshes = [obj.data for obj in set(bpy.data.objects) - before if obj.type == "MESH"]
assert len(meshes) == 1
mesh = meshes[0]
mesh.calc_loop_triangles()
result = {"version": bpy.app.version_string, "vertices": len(mesh.vertices),
          "triangles": len(mesh.loop_triangles), "materials": [m.name for m in mesh.materials]}
assert result["vertices"] == 4 and result["triangles"] == 4 and result["materials"] == ["AgentStone"]
Path(output).write_text(json.dumps(result))
