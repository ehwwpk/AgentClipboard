using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

public static class MeshReceipt
{
    [Serializable]
    private class Result
    {
        public string version;
        public int uniquePositions;
        public int triangles;
        public string[] materials;
    }

    public static void Check()
    {
        const string path = "Assets/stone.obj";
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
        var model = AssetDatabase.LoadAssetAtPath<GameObject>(path);
        if (model == null) throw new InvalidDataException("OBJ model was not imported.");
        var mesh = model.GetComponentsInChildren<MeshFilter>().Single().sharedMesh;
        var result = new Result {
            version = Application.unityVersion,
            uniquePositions = mesh.vertices.Distinct().Count(),
            triangles = mesh.triangles.Length / 3,
            materials = model.GetComponentsInChildren<Renderer>()
                .SelectMany(r => r.sharedMaterials).Select(m => m ? m.name : "").Distinct().ToArray()
        };
        if (result.uniquePositions != 4 || result.triangles != 4)
            throw new InvalidDataException("Imported geometry differed from the fixture.");
        var directory = Directory.GetParent(Application.dataPath).FullName;
        File.WriteAllText(Path.Combine(directory, "mesh-check.json"), JsonUtility.ToJson(result));
    }
}
