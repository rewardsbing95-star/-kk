using BoneLib.BoneMenu;
using BoneLib;
using HarmonyLib;
using Il2CppSLZ.Marrow.AI;
using Il2CppSLZ.Marrow.Combat;
using Il2CppSLZ.Marrow;
using MelonLoader;
using System.Collections.Generic;
using System;
using UnityEngine;

[assembly: MelonInfo(typeof(GoreMod.Core), "GoreMod", "0.1.0", "You")]
[assembly: MelonGame("Stress Level Zero", "BONELAB")]

namespace GoreMod
{
    public class Core : MelonMod
    {
        public static bool Enabled = true;
        public static float BreakForce = 45f, SeverForce = 90f, BladeBonus = 3f;
        const int MaxDecals = 150; // kept low for Quest

        static readonly Queue<GameObject> Decals = new Queue<GameObject>();
        static readonly List<Wound> Wounds = new List<Wound>();
        static readonly HashSet<int> Tracked = new HashSet<int>();
        static readonly Dictionary<Transform, float> Jaws = new Dictionary<Transform, float>();
        static readonly HandBlood Left = new HandBlood(), Right = new HandBlood();
        static Material _blood, _flesh, _bone;
        float _nextScan;

        class Wound { public Transform At; public float Until, Next; }
        class HandBlood { public float Amount; public Vector3 Last; public List<GameObject> Stains = new List<GameObject>(); }

        public override void OnInitializeMelon()
        {
            Page page = Page.Root.CreatePage("Gore", Color.red);
            page.CreateBool("Enabled", Color.white, Enabled, v => Enabled = v);
            page.CreateFloat("Break force", Color.white, BreakForce, 5f, 10f, 300f, v => BreakForce = v);
            page.CreateFloat("Sever force", Color.white, SeverForce, 10f, 30f, 600f, v => SeverForce = v);
            page.CreateFunction("Clean up blood", Color.cyan, Clean);
            Hooking.OnLevelUnloaded += Reset;
        }

        static void Reset()
        {
            Clean();
            Wounds.Clear(); Tracked.Clear(); Jaws.Clear();
        }

        static void Clean()
        {
            foreach (var d in Drops) if (d.Go != null) UnityEngine.Object.Destroy(d.Go);
            Drops.Clear(); Runs.Clear(); Pools.Clear();
            Anatomy.Reset();
            while (Decals.Count > 0) { var d = Decals.Dequeue(); if (d != null) UnityEngine.Object.Destroy(d); }
            foreach (var h in new[] { Left, Right })
            {
                foreach (var s in h.Stains) if (s != null) UnityEngine.Object.Destroy(s);
                h.Stains.Clear(); h.Amount = 0;
            }
        }

        public static Material Mat(Color c)
        {
            Shader s = Shader.Find("Universal Render Pipeline/Lit");
            if (s == null) s = Shader.Find("Universal Render Pipeline/Unlit");
            if (s == null) s = Shader.Find("Sprites/Default");
            Material m;
            if (s != null) m = new Material(s);
            else
            {
                // Stripped shaders: borrow the default material from a primitive.
                var temp = GameObject.CreatePrimitive(PrimitiveType.Cube);
                m = new Material(temp.GetComponent<Renderer>().sharedMaterial);
                UnityEngine.Object.Destroy(temp);
            }
            Setup(m, c);
            return m;
        }
        static void Setup(Material m, Color c)
        {
            m.color = c; m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
            if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.97f);
        }
        static Material Blood => _blood != null ? _blood : _blood = Mat(new Color(0.32f, 0.003f, 0.006f));
        static Material Flesh => _flesh != null ? _flesh : _flesh = Mat(new Color(0.45f, 0.06f, 0.05f));
        static Material Bone => _bone != null ? _bone : _bone = Mat(new Color(0.85f, 0.8f, 0.65f));

        // Irregular blob lying flat on a surface, so no textures are needed.
        public static GameObject Splat(Vector3 point, Vector3 normal, float radius, Transform parent)
        {
            const int n = 18;
            float phase = UnityEngine.Random.value * 6f;
            var verts = new Vector3[n + 1];
            var tris = new int[n * 3];
            for (int i = 0; i < n; i++)
            {
                float a = i * Mathf.PI * 2f / n;
                float r = radius * (1f + 0.22f * Mathf.Sin(a * 3f + phase) + UnityEngine.Random.Range(-0.12f, 0.12f));
                verts[i + 1] = new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, 0f);
                tris[i * 3] = 0;
                tris[i * 3 + 1] = (i + 1) % n + 1;
                tris[i * 3 + 2] = i + 1;
            }
            verts[0] = new Vector3(0f, 0f, -Mathf.Min(radius * 0.18f, 0.008f)); // raised centre catches light
            var mesh = new Mesh();
            mesh.vertices = verts;
            mesh.triangles = tris;
            mesh.RecalculateNormals();

            var go = new GameObject("GoreSplat");
            go.AddComponent<MeshFilter>().mesh = mesh;
            go.AddComponent<MeshRenderer>().material = Blood;
            go.transform.position = point + normal * UnityEngine.Random.Range(0.002f, 0.006f);
            go.transform.rotation = Quaternion.LookRotation(-normal);
            if (parent != null) go.transform.SetParent(parent, true);

            Decals.Enqueue(go);
            while (Decals.Count > MaxDecals) { var old = Decals.Dequeue(); if (old != null) UnityEngine.Object.Destroy(old); }
            return go;
        }

        class Drop { public GameObject Go; public Vector3 V; public float Life; }
        class Run { public Transform T; public float Left; }
        static readonly List<Drop> Drops = new List<Drop>();
        static readonly List<Run> Runs = new List<Run>();
        static readonly List<GameObject> Pools = new List<GameObject>();
        const int MaxDrops = 70;

        public static void Droplet(Vector3 from, Vector3 velocity)
        {
            if (Drops.Count >= MaxDrops) return;
            var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            var col = go.GetComponent<Collider>();
            col.enabled = false;
            UnityEngine.Object.Destroy(col);
            go.GetComponent<Renderer>().material = Blood;
            go.transform.position = from;
            Drops.Add(new Drop { Go = go, V = velocity, Life = 2f });
        }

        static void Flow(float dt)
        {
            for (int i = Drops.Count - 1; i >= 0; i--)
            {
                var d = Drops[i];
                if (d.Go == null) { Drops.RemoveAt(i); continue; }
                d.Life -= dt;
                d.V += Physics.gravity * dt;
                Vector3 p = d.Go.transform.position;
                float step = d.V.magnitude * dt;
                if (step > 0f && Physics.Raycast(p, d.V.normalized, out RaycastHit hit, step, ~0, QueryTriggerInteraction.Ignore))
                {
                    Land(hit);
                    d.Life = 0f;
                }
                if (d.Life <= 0f) { UnityEngine.Object.Destroy(d.Go); Drops.RemoveAt(i); continue; }
                d.Go.transform.position = p + d.V * dt;
                d.Go.transform.rotation = Quaternion.LookRotation(d.V);
                d.Go.transform.localScale = new Vector3(0.012f, 0.012f, 0.012f + d.V.magnitude * 0.012f);
            }

            // Streaks that crawl down walls.
            for (int i = Runs.Count - 1; i >= 0; i--)
            {
                var r = Runs[i];
                if (r.T == null || r.Left <= 0f) { Runs.RemoveAt(i); continue; }
                float grow = 0.04f * dt;
                r.Left -= grow;
                var sc = r.T.localScale;
                sc.y += grow / 0.024f;
                r.T.localScale = sc;
                r.T.position += Vector3.down * grow * 0.5f;
            }
        }

        static void Land(RaycastHit hit)
        {
            if (hit.rigidbody != null) { Splat(hit.point, hit.normal, 0.018f, hit.transform); return; }
            if (hit.normal.y > 0.8f)
            {
                // Drops landing together merge into one growing pool.
                Pools.RemoveAll(x => x == null);
                foreach (var pool in Pools)
                {
                    float size = pool.transform.localScale.x;
                    if (Vector3.Distance(pool.transform.position, hit.point) > 0.05f * size + 0.08f) continue;
                    if (size < 8f) pool.transform.localScale = new Vector3(size + 0.08f, size + 0.08f, 1f);
                    return;
                }
                Pools.Add(Splat(hit.point, hit.normal, 0.045f, null));
                return;
            }
            var mark = Splat(hit.point, hit.normal, 0.012f, null);
            if (Mathf.Abs(hit.normal.y) < 0.4f)
                Runs.Add(new Run { T = mark.transform, Left = UnityEngine.Random.Range(0.05f, 0.35f) });
        }

        public static void Spray(Vector3 from, int count)
        {
            for (int i = 0; i < count; i++)
                Droplet(from, UnityEngine.Random.insideUnitSphere * 2.5f + Vector3.up * UnityEngine.Random.value);
            if (!Player.HandsExist) return;
            Stain(Left, Player.LeftHand, from);
            Stain(Right, Player.RightHand, from);
        }

        public static void Bleed(Transform at, float seconds) =>
            Wounds.Add(new Wound { At = at, Until = Time.time + seconds });

        public static void BreakJaw(Transform jaw)
        {
            if (Jaws.ContainsKey(jaw)) return;
            Jaws[jaw] = UnityEngine.Random.Range(20f, 35f);
            for (int i = 0; i < 6; i++)
                Chunk(PrimitiveType.Cube, jaw.position + UnityEngine.Random.insideUnitSphere * 0.04f,
                    UnityEngine.Random.rotation, Vector3.one * 0.012f, true);
            Spray(jaw.position, 12);
        }

        public static GameObject Chunk(PrimitiveType type, Vector3 pos, Quaternion rot, Vector3 size, bool bone)
        {
            var go = GameObject.CreatePrimitive(type);
            go.transform.position = pos;
            go.transform.rotation = rot;
            go.transform.localScale = size;
            go.GetComponent<Renderer>().material = bone ? Bone : Flesh;
            go.AddComponent<Rigidbody>().mass = 1.5f;
            Decals.Enqueue(go);
            return go;
        }

        static void Stain(HandBlood h, Hand hand, Vector3 source)
        {
            if (Vector3.Distance(hand.transform.position, source) > 1f) return;
            h.Amount = 1f;
            if (h.Stains.Count >= 10) return;
            for (int i = 0; i < 4; i++)
            {
                Vector3 n = UnityEngine.Random.onUnitSphere;
                h.Stains.Add(Splat(hand.transform.position + n * 0.04f, n, 0.018f, hand.transform));
            }
        }

        static void Smear(HandBlood h, Hand hand)
        {
            Vector3 p = hand.transform.position;
            foreach (var w in Wounds)
                if (w.At != null && Vector3.Distance(w.At.position, p) < 0.15f) Stain(h, hand, p);

            if (h.Amount <= 0f || Vector3.Distance(p, h.Last) < 0.03f) return;
            Transform rig = Player.RigManager.transform;
            Transform t = hand.transform;
            foreach (var dir in new[] { t.forward, -t.forward, t.right, -t.right, t.up, -t.up })
            {
                foreach (var hit in Physics.RaycastAll(p, dir, 0.11f, ~0, QueryTriggerInteraction.Ignore))
                {
                    if (hit.transform.IsChildOf(rig)) continue;
                    Splat(hit.point, hit.normal, 0.02f + 0.03f * h.Amount,
                        hit.rigidbody != null ? hit.transform : null);
                    h.Last = p;
                    h.Amount -= 0.02f;
                    return;
                }
            }
        }

        public override void OnUpdate()
        {
            if (!Enabled || !Player.HandsExist) return;

            if (Time.time > _nextScan)
            {
                _nextScan = Time.time + 2f;
                foreach (var brain in UnityEngine.Object.FindObjectsOfType<AIBrain>()) Track(brain);
            }

            for (int i = Wounds.Count - 1; i >= 0; i--)
            {
                var w = Wounds[i];
                if (w.At == null || Time.time > w.Until) { Wounds.RemoveAt(i); continue; }
                if (Time.time < w.Next) continue;
                float strength = Mathf.Clamp01((w.Until - Time.time) / 8f);
                float beat = Mathf.Max(0f, Mathf.Sin(Time.time * 7f)); // heartbeat spurts
                w.Next = Time.time + 0.06f;
                Droplet(w.At.position, w.At.up * beat * 2.2f * strength
                    + UnityEngine.Random.insideUnitSphere * 0.35f);
            }
            Flow(Time.deltaTime);

            Smear(Left, Player.LeftHand);
            Smear(Right, Player.RightHand);
            Anatomy.Update();
        }

        public override void OnFixedUpdate()
        {
            if (Enabled && Player.HandsExist) Anatomy.FixedStep();
        }

        // After animation, so the broken jaw stays hanging.
        public override void OnLateUpdate()
        {
            foreach (var j in Jaws)
                if (j.Key != null) j.Key.localRotation *= Quaternion.Euler(j.Value, j.Value * 0.3f, 0f);
        }

        static void Track(AIBrain brain)
        {
            if (!Tracked.Add(brain.GetInstanceID())) return;
            var bones = new List<Transform>();
            foreach (var smr in brain.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                foreach (var b in smr.bones) if (b != null) bones.Add(b);

            var bodies = brain.GetComponentsInChildren<Rigidbody>(true);
            foreach (var rb in bodies)
            {
                var limb = rb.gameObject.AddComponent<Limb>();
                limb.Brain = brain;
                limb.Body = rb;
                limb.Joint = rb.GetComponent<ConfigurableJoint>();
                limb.All = bodies;
                limb.Bones = bones;
            }
            MelonLogger.Msg($"Gore ready on {brain.name}: {bodies.Length} bodies, {bones.Count} bones");
        }
    }

    [RegisterTypeInIl2Cpp]
    public partial class Limb : MonoBehaviour
    {
        public Limb(IntPtr ptr) : base(ptr) { }

        public AIBrain Brain;
        public Rigidbody Body;
        public ConfigurableJoint Joint;
        public Rigidbody[] All;
        public List<Transform> Bones;

        bool _broken, _severed;
        float _cooldown;
        Transform _hidden;
        Vector3 _scale;
        readonly List<Collider> _off = new List<Collider>();

        void OnCollisionEnter(Collision c)
        {
            if (!Core.Enabled || Body == null || c.contacts.Length == 0) return;
            if (c.transform.IsChildOf(Brain.transform)) return;

            float speed = c.relativeVelocity.magnitude;
            var contact = c.contacts[0];
            if (Anatomy.IsBlade(c.collider))
            {
                // A thrust goes in; a fast swing also chops.
                float into = Mathf.Abs(Vector3.Dot(c.relativeVelocity, contact.normal));
                if (into > 1.2f) Anatomy.Stab(c.collider, contact.thisCollider, this, contact.point);
                if (speed > 4f) Hit(Mathf.Max(c.impulse.magnitude, speed * 8f) * Core.BladeBonus, contact.point);
                return;
            }
            if (speed < 2.5f) return; // touching and pushing do nothing
            float force = c.impulse.magnitude;
            if (c.gameObject.name.StartsWith("GoreBone")) force = speed * 14f;
            else if (c.rigidbody == null) force *= 0.4f; // falls are gentler than weapons
            Hit(force, contact.point);
        }

        int _shots;
        public void Shot(Vector3 point)
        {
            // Every bullet wounds; the third in one part breaks it.
            Core.Spray(point, 10);
            Core.Bleed(transform, 6f);
            var health = Brain.behaviour != null ? Brain.behaviour.health : null;
            if (health != null) health.TakeDamage(1, new Attack { damage = 15f });
            if (++_shots >= 3 && !_severed) Break();
        }

        public void Hit(float force, Vector3 point)
        {
            if (_severed || Time.time < _cooldown || force < Core.BreakForce) return;
            _cooldown = Time.time + 0.25f;

            var health = Brain.behaviour != null ? Brain.behaviour.health : null;
            if (health != null) health.TakeDamage(1, new Attack { damage = force });

            Core.Spray(point, 6);
            Core.Bleed(transform, 8f);

            string n = name.ToLower();
            if (n.Contains("head")) TryBreakJaw();
            bool limb = n.Contains("head") || n.Contains("arm") || n.Contains("hand")
                        || n.Contains("leg") || n.Contains("foot") || n.Contains("elbow") || n.Contains("knee");

            if (force >= Core.SeverForce && limb && Joint != null) Sever();
            else Break();
        }

        void TryBreakJaw()
        {
            foreach (var b in Bones)
                if (b.name.ToLower().Contains("jaw")) { Core.BreakJaw(b); return; }
        }

        void Break()
        {
            if (Joint == null) return;
            _broken = true;
            Joint.angularXMotion = Joint.angularYMotion = Joint.angularZMotion = ConfigurableJointMotion.Free;
            Loosen();
        }

        void Loosen()
        {
            var limp = new JointDrive();
            Joint.slerpDrive = limp;
            Joint.angularXDrive = limp;
            Joint.angularYZDrive = limp;
        }

        // The NPC's controller keeps restoring muscle strength, so keep it limp.
        void FixedUpdate()
        {
            if (_broken && Joint != null) Loosen();
        }

        void Sever()
        {
            _severed = true;

            float best = 0.25f;
            foreach (var b in Bones)
            {
                float d = Vector3.Distance(b.position, transform.position);
                if (d < best) { best = d; _hidden = b; }
            }
            if (_hidden == null) { Break(); return; }
            _scale = _hidden.localScale;
            _hidden.localScale = Vector3.one * 0.001f;

            // Turn off collision on this part and everything jointed below it.
            foreach (var rb in All)
            {
                var walk = rb;
                for (int i = 0; i < 8 && walk != null; i++)
                {
                    if (walk.Pointer == Body.Pointer)
                    {
                        foreach (var col in rb.GetComponents<Collider>())
                            if (col.enabled) { col.enabled = false; _off.Add(col); }
                        break;
                    }
                    var j = walk.GetComponent<ConfigurableJoint>();
                    walk = j != null ? j.connectedBody : null;
                }
            }

            bool head = name.ToLower().Contains("head");
            var size = head ? Vector3.one * 0.2f : new Vector3(0.11f, 0.17f, 0.11f);
            var piece = Core.Chunk(head ? PrimitiveType.Sphere : PrimitiveType.Capsule,
                transform.position, transform.rotation, size, false);
            piece.GetComponent<Rigidbody>().velocity = Body.velocity + UnityEngine.Random.onUnitSphere * 2f;
            Core.Bleed(piece.transform, 6f);

            // Ragged stump with a snapped bone, left on the body.
            var anchor = Joint.connectedBody != null ? Joint.connectedBody.transform : transform;
            for (int i = 0; i < 7; i++)
                Stump(PrimitiveType.Sphere, anchor, UnityEngine.Random.insideUnitSphere * 0.04f,
                    Vector3.one * UnityEngine.Random.Range(0.025f, 0.06f), false);
            Stump(PrimitiveType.Cylinder, anchor, Vector3.zero, new Vector3(0.025f, 0.05f, 0.025f), true);
            for (int i = 0; i < 8; i++)
                Core.Chunk(PrimitiveType.Sphere, transform.position + UnityEngine.Random.insideUnitSphere * 0.08f,
                    UnityEngine.Random.rotation, new Vector3(0.045f, 0.025f, 0.035f), false);

            for (int i = 0; i < 3; i++)
                Core.Chunk(PrimitiveType.Cube, transform.position, UnityEngine.Random.rotation,
                    new Vector3(0.02f, 0.02f, 0.07f), true);

            Core.Bleed(Joint.connectedBody != null ? Joint.connectedBody.transform : transform, 20f);
            Anatomy.Bone(transform.position);
            Core.Spray(transform.position, 45);

            var health = Brain.behaviour != null ? Brain.behaviour.health : null;
            if (health != null && head) health.TakeDamage(1, new Attack { damage = 10000f });
        }

        readonly List<GameObject> _stumps = new List<GameObject>();
        void Stump(PrimitiveType type, Transform parent, Vector3 offset, Vector3 size, bool bone)
        {
            var go = Core.Chunk(type, transform.position + offset, transform.rotation, size, bone);
            var col = go.GetComponent<Collider>();
            col.enabled = false;
            UnityEngine.Object.Destroy(go.GetComponent<Rigidbody>());
            go.transform.SetParent(parent, true);
            _stumps.Add(go);
        }

        // NPCs are pooled: put them back together before reuse.
        void OnDisable()
        {
            if (_hidden != null) _hidden.localScale = _scale;
            foreach (var col in _off) if (col != null) col.enabled = true;
            _off.Clear();
            foreach (var g in _stumps) if (g != null) UnityEngine.Object.Destroy(g);
            _stumps.Clear();
            _shots = 0;
            _cut = 0f;
            _opened = false;
            _hidden = null;
            _severed = _broken = false;
        }
    }

    // Bullets are not physics objects, so raycast from the muzzle on each shot.
    [HarmonyPatch(typeof(Gun), nameof(Gun.OnFire))]
    static class GunPatch
    {
        static void Postfix(Gun __instance)
        {
            var muzzle = __instance.firePointTransform;
            if (!Core.Enabled || muzzle == null) return;
            if (!Physics.Raycast(muzzle.position, muzzle.forward, out RaycastHit hit, 60f, ~0,
                    QueryTriggerInteraction.Ignore)) return;
            var limb = hit.collider.GetComponentInParent<Limb>();
            if (limb != null) limb.Shot(hit.point);
        }
    }
}

namespace GoreMod
{
    // Sawing, stabbing, insides, and grabbable pieces.
    public static class Anatomy
    {
        class Item { public GameObject Go; public bool Bone, Sharp; public float Filed; public Vector3 Last; }
        class Stick { public Collider Blade, Flesh; public Limb Limb; public Vector3 Point, Last; }
        class Grab { public Item Item; public Vector3 Offset, Prev, Velocity; public Quaternion Turn; }

        static readonly List<Item> Items = new List<Item>();
        static readonly List<Stick> Sticks = new List<Stick>();
        static readonly Grab[] Held = new Grab[2];
        static readonly string[] Blades = { "knife", "sword", "axe", "katana", "machete", "cleaver", "sharpbone" };

        public static bool IsBlade(Collider c)
        {
            string n = (c.name + " " + c.transform.root.name).ToLower();
            foreach (var b in Blades) if (n.Contains(b)) return true;
            return false;
        }

        public static void Reset()
        {
            Items.Clear(); Sticks.Clear(); Held[0] = Held[1] = null;
        }

        static GameObject Piece(PrimitiveType type, Vector3 pos, Vector3 size, Color color, bool bone, string name)
        {
            var go = Core.Chunk(type, pos, Random.rotation, size, bone);
            go.name = name;
            if (!bone) go.GetComponent<Renderer>().material = Core.Mat(color);
            Items.Add(new Item { Go = go, Bone = bone });
            return go;
        }

        public static void Bone(Vector3 pos) =>
            Piece(PrimitiveType.Capsule, pos, new Vector3(0.04f, 0.14f, 0.04f), Color.white, true, "GoreBone");

        // What shows when a part is cut open.
        public static void Open(Transform part, Vector3 point, bool torso)
        {
            var muscle = new Color(0.5f, 0.02f, 0.03f);
            Core.Splat(point, (point - part.position).normalized, 0.06f, part);
            for (int i = 0; i < 5; i++)
                Piece(PrimitiveType.Capsule, point + Random.insideUnitSphere * 0.03f,
                    new Vector3(0.018f, 0.04f, 0.018f), muscle, false, "GoreMuscle");
            if (!torso) { Bone(point); return; }

            Piece(PrimitiveType.Sphere, point, new Vector3(0.09f, 0.11f, 0.08f),
                new Color(0.35f, 0.01f, 0.05f), false, "GoreHeart");
            Piece(PrimitiveType.Sphere, point, new Vector3(0.16f, 0.07f, 0.1f),
                new Color(0.22f, 0.04f, 0.03f), false, "GoreLiver");
            for (int i = 0; i < 2; i++)
                Piece(PrimitiveType.Sphere, point, new Vector3(0.07f, 0.12f, 0.06f),
                    new Color(0.7f, 0.35f, 0.38f), false, "GoreLung");
            for (int i = 0; i < 9; i++)
                Piece(PrimitiveType.Capsule, point + Random.insideUnitSphere * 0.05f,
                    new Vector3(0.035f, 0.05f, 0.035f), new Color(0.75f, 0.4f, 0.38f), false, "GoreGut");
        }

        public static void Stab(Collider blade, Collider flesh, Limb limb, Vector3 point)
        {
            foreach (var s in Sticks) if (s.Blade == blade && s.Flesh == flesh) return;
            Physics.IgnoreCollision(blade, flesh, true);
            Sticks.Add(new Stick { Blade = blade, Flesh = flesh, Limb = limb,
                Point = limb.transform.InverseTransformPoint(point),
                Last = limb.transform.InverseTransformPoint(blade.transform.position) });
            Core.Spray(point, 8);
            Core.Bleed(limb.transform, 8f);
        }

        // A blade inside flesh is dragged on, and moving it cuts.
        public static void FixedStep()
        {
            for (int i = Sticks.Count - 1; i >= 0; i--)
            {
                var s = Sticks[i];
                if (s.Blade == null || s.Flesh == null || s.Limb == null) { Sticks.RemoveAt(i); continue; }
                Vector3 point = s.Limb.transform.TransformPoint(s.Point);
                if (!s.Flesh.enabled || Vector3.Distance(s.Blade.ClosestPoint(point), point) > 0.1f)
                {
                    Physics.IgnoreCollision(s.Blade, s.Flesh, false);
                    Sticks.RemoveAt(i);
                    continue;
                }
                var rb = s.Blade.attachedRigidbody;
                if (rb != null && !rb.isKinematic) rb.AddForce(-rb.velocity * 30f, ForceMode.Acceleration);
                Vector3 now = s.Limb.transform.InverseTransformPoint(s.Blade.transform.position);
                float moved = Vector3.Distance(now, s.Last);
                s.Last = now;
                if (moved > 0.003f) s.Limb.Cut(moved, point);
            }

            for (int h = 0; h < 2; h++)
            {
                var g = Held[h];
                if (g == null || g.Item.Go == null) continue;
                var t = (h == 0 ? Player.LeftHand : Player.RightHand).transform;
                var rb = g.Item.Go.GetComponent<Rigidbody>();
                rb.MovePosition(t.TransformPoint(g.Offset));
                rb.MoveRotation(t.rotation * g.Turn);
            }
        }

        public static void Update()
        {
            Items.RemoveAll(x => x.Go == null);
            Hold(0, Player.LeftHand, Player.LeftController.GetGripForce());
            Hold(1, Player.RightHand, Player.RightController.GetGripForce());
        }

        static void Hold(int h, Hand hand, float squeeze)
        {
            var g = Held[h];
            Vector3 p = hand.transform.position;
            if (g == null)
            {
                if (squeeze < 0.7f || hand.m_CurrentAttachedGO != null) return;
                foreach (var item in Items)
                {
                    if (Vector3.Distance(item.Go.transform.position, p) > 0.14f) continue;
                    if (Held[1 - h] != null && Held[1 - h].Item == item) continue;
                    item.Go.GetComponent<Rigidbody>().isKinematic = true;
                    Held[h] = new Grab { Item = item, Prev = p,
                        Offset = hand.transform.InverseTransformPoint(item.Go.transform.position),
                        Turn = Quaternion.Inverse(hand.transform.rotation) * item.Go.transform.rotation };
                    return;
                }
                return;
            }

            if (g.Item.Go == null) { Held[h] = null; return; }
            g.Velocity = (p - g.Prev) / Mathf.Max(Time.deltaTime, 0.001f);
            g.Prev = p;
            if (squeeze < 0.4f)
            {
                var rb = g.Item.Go.GetComponent<Rigidbody>();
                rb.isKinematic = false;
                rb.velocity = g.Velocity;
                Held[h] = null;
                return;
            }
            if (g.Item.Bone && !g.Item.Sharp) File(g.Item);
        }

        // Scrape a held bone along a wall or floor to sharpen it.
        static void File(Item item)
        {
            var t = item.Go.transform;
            Vector3 tip = t.position + t.up * 0.14f;
            float moved = Vector3.Distance(tip, item.Last);
            item.Last = tip;
            if (moved < 0.004f || moved > 0.2f) return;
            foreach (var col in Physics.OverlapSphere(tip, 0.04f, ~0, QueryTriggerInteraction.Ignore))
            {
                if (col.attachedRigidbody != null || col.transform.IsChildOf(Player.RigManager.transform)) continue;
                item.Filed += moved;
                break;
            }
            if (item.Filed < 1.5f) return;

            item.Sharp = true;
            item.Go.name = "SharpBone";
            var mesh = new Mesh(); // four-sided spike
            mesh.vertices = new[] { new Vector3(0, 1.3f, 0), new Vector3(0.5f, -1, 0),
                new Vector3(0, -1, 0.5f), new Vector3(-0.5f, -1, 0), new Vector3(0, -1, -0.5f) };
            mesh.triangles = new[] { 0,2,1, 0,3,2, 0,4,3, 0,1,4, 1,2,3, 1,3,4 };
            mesh.RecalculateNormals();
            item.Go.GetComponent<MeshFilter>().mesh = mesh;
        }
    }

    public partial class Limb
    {
        float _cut;
        bool _opened;

        public void Cut(float distance, Vector3 point)
        {
            if (_severed || !Core.Enabled) return;
            _cut += distance;
            if (Random.value < 0.15f) Core.Spray(point, 2);

            string n = name.ToLower();
            bool torso = n.Contains("spine") || n.Contains("chest") || n.Contains("hips") || n.Contains("pelvis");
            if (!_opened && _cut > 0.25f)
            {
                _opened = true;
                Anatomy.Open(transform, point, torso);
                Core.Bleed(transform, 15f);
            }
            if (_cut > 0.9f && !torso && Joint != null) Sever();
        }

        void OnCollisionStay(Collision c)
        {
            if (c.contacts.Length == 0 || !Anatomy.IsBlade(c.collider)) return;
            var contact = c.contacts[0];
            float slide = Vector3.ProjectOnPlane(c.relativeVelocity, contact.normal).magnitude;
            if (slide > 0.2f) Cut(slide * Time.fixedDeltaTime, contact.point);
        }
    }
}
