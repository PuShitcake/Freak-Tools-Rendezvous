using System.Globalization;
using System.Numerics;
using System.Text;

namespace QcModelMaker;

internal sealed class Smd
{
    internal record Bone(int Index, string Name, int Parent, string Pose);
    private readonly string[] lines;
    private readonly int triangles;
    public string FilePath { get; }

    public Smd(string file)
    {
        FilePath = file;
        lines = File.ReadAllLines(file);
        triangles = Array.FindIndex(lines, line => line.Trim().Equals("triangles", StringComparison.OrdinalIgnoreCase));
    }

    private IEnumerable<int> TrianglePositions()
    {
        if (triangles < 0) yield break;
        for (int line = triangles + 1; line < lines.Length; line += 4)
        {
            while (line < lines.Length && lines[line].Trim().Length == 0) line++;
            if (line >= lines.Length || lines[line].Trim() == "end") yield break;
            if (line + 3 >= lines.Length) throw new InvalidDataException($"Incomplete triangle in {FilePath}");
            yield return line;
        }
    }

    public IEnumerable<string> Materials() => TrianglePositions().Select(line => lines[line].Trim());

    public void ReplaceMaterials(Dictionary<string, string> aliases)
    {
        bool changed = false;
        foreach (int position in TrianglePositions())
        {
            string old = lines[position].Trim();
            if (!aliases.TryGetValue(Qc.MaterialName(old), out string? alias) || alias == old) continue;
            lines[position] = alias;
            changed = true;
        }
        if (changed) File.WriteAllLines(FilePath, lines);
    }

    public List<Bone> ReadRig()
    {
        int nodes = Array.FindIndex(lines, line => line.Trim() == "nodes");
        int pose = Array.FindIndex(lines, line => line.Trim() == "time 0");
        if (nodes < 0 || pose < 0) throw new InvalidDataException($"Missing reference skeleton in {FilePath}");
        var local = new Dictionary<int, string>();
        for (int line = pose + 1; line < lines.Length && lines[line].Trim() != "end"; line++)
        {
            string[] fields = Fields(lines[line]);
            if (fields.Length == 7) local[Number(fields[0])] = string.Join(' ', fields.Skip(1));
        }
        var rig = new List<Bone>();
        for (int line = nodes + 1; line < lines.Length && lines[line].Trim() != "end"; line++)
        {
            var tokens = ValveText.Read(lines[line]);
            if (tokens.Count == 0) continue;
            int id = Number(tokens[0].Value);
            rig.Add(new(id, tokens[1].Value, Number(tokens[2].Value),
                local.GetValueOrDefault(id) ?? throw new InvalidDataException($"Bone {id} has no rest pose in {FilePath}")));
        }
        return rig.OrderBy(bone => bone.Index).ToList();
    }

    public void Rebind(string destination, IReadOnlyList<Bone> playerRig, string prefix, Dictionary<string, string> aliases)
    {
        var sourceRig = ReadRig();
        var targetRig = playerRig.ToList();
        var playerBones = playerRig.ToDictionary(bone => bone.Name, StringComparer.OrdinalIgnoreCase);
        var assigned = new Dictionary<int, int>();
        int nextId = targetRig.Max(bone => bone.Index) + 1;
        bool attached = false;
        foreach (var bone in sourceRig)
        {
            if (playerBones.TryGetValue(bone.Name, out var match))
            {
                assigned.Add(bone.Index, match.Index);
                attached = true;
                continue;
            }
            int parent = bone.Parent < 0 ? -1 : assigned[bone.Parent];
            assigned.Add(bone.Index, nextId);
            targetRig.Add(new(nextId++, prefix + "_" + bone.Name, parent, bone.Pose));
        }
        if (!attached) throw new InvalidDataException($"{Path.GetFileName(FilePath)} has no bones in common with the player model.");

        var sourceWorld = WorldTransforms(sourceRig);
        var targetWorld = WorldTransforms(targetRig);
        var transforms = new Dictionary<int, Matrix4x4>();
        foreach (var bone in sourceRig)
        {
            Matrix4x4.Invert(sourceWorld[bone.Index], out var inverse);
            transforms.Add(bone.Index, inverse * targetWorld[assigned[bone.Index]]);
        }

        using var output = new StreamWriter(destination, false, new UTF8Encoding(false));
        output.WriteLine("version 1\nnodes");
        foreach (var bone in targetRig) output.WriteLine($"{bone.Index} \"{bone.Name}\" {bone.Parent}");
        output.WriteLine("end\nskeleton\n  time 0");
        foreach (var bone in targetRig) output.WriteLine($"    {bone.Index} {bone.Pose}");
        output.WriteLine("end\ntriangles");
        foreach (int triangle in TrianglePositions())
        {
            string material = Qc.MaterialName(lines[triangle].Trim());
            output.WriteLine(aliases.GetValueOrDefault(material, material));
            for (int vertex = 1; vertex <= 3; vertex++)
                WriteVertex(output, lines[triangle + vertex], assigned, transforms);
        }
        output.WriteLine("end");
    }

    private static void WriteVertex(TextWriter output, string line, Dictionary<int, int> mapping,
        Dictionary<int, Matrix4x4> transforms)
    {
        var fields = Fields(line);
        int parent = Number(fields[0]);
        var position = new Vector3(Float(fields[1]), Float(fields[2]), Float(fields[3]));
        var normal = new Vector3(Float(fields[4]), Float(fields[5]), Float(fields[6]));
        int links = fields.Length >= 10 ? Number(fields[9]) : 0;
        var targetPosition = Vector3.Zero;
        var targetNormal = Vector3.Zero;
        float total = 0;
        for (int link = 0; link < links; link++)
        {
            int field = 10 + link * 2;
            int bone = Number(fields[field]);
            float weight = Float(fields[field + 1]);
            var transform = transforms[bone];
            targetPosition += Vector3.Transform(position, transform) * weight;
            targetNormal += Vector3.TransformNormal(normal, transform) * weight;
            total += weight;
            fields[field] = mapping[bone].ToString(CultureInfo.InvariantCulture);
        }
        if (total > 0)
        {
            targetPosition /= total;
            targetNormal = targetNormal.LengthSquared() > 0 ? Vector3.Normalize(targetNormal) : normal;
        }
        else
        {
            targetPosition = Vector3.Transform(position, transforms[parent]);
            targetNormal = Vector3.TransformNormal(normal, transforms[parent]);
        }
        fields[0] = mapping[parent].ToString(CultureInfo.InvariantCulture);
        fields[1] = Format(targetPosition.X);
        fields[2] = Format(targetPosition.Y);
        fields[3] = Format(targetPosition.Z);
        fields[4] = Format(targetNormal.X);
        fields[5] = Format(targetNormal.Y);
        fields[6] = Format(targetNormal.Z);
        output.WriteLine(string.Join(' ', fields));
    }

    private static Dictionary<int, Matrix4x4> WorldTransforms(IEnumerable<Bone> rig)
    {
        var result = new Dictionary<int, Matrix4x4>();
        foreach (var bone in rig)
        {
            var p = Fields(bone.Pose);
            var matrix = Matrix4x4.CreateRotationX(Float(p[3])) * Matrix4x4.CreateRotationY(Float(p[4])) *
                Matrix4x4.CreateRotationZ(Float(p[5])) * Matrix4x4.CreateTranslation(Float(p[0]), Float(p[1]), Float(p[2]));
            result.Add(bone.Index, bone.Parent < 0 ? matrix : matrix * result[bone.Parent]);
        }
        return result;
    }

    private static string[] Fields(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    private static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);
    private static float Float(string text) => float.Parse(text, CultureInfo.InvariantCulture);
    private static string Format(float number) => number.ToString("0.000000", CultureInfo.InvariantCulture);
}
