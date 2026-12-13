using System;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace RaceBoot
{
    // ENHANCED force feedback (Scud Race style), an option on top of Ffb: it changes the spring, the damper and the
    // constant force that Ffb.Tick is about to send. Off, nothing changes.
    //
    // The 9OsGP car never really slides: the game cancels its sideways speed and, in a drift, only turns the body
    // ("car body drift angle" FSM, drift_angle in degrees, + = nose to the right). So the forces come from:
    // - cornering: turn rate x speed (the lateral acceleration) gives a self-aligning pull back to the centre;
    // - drifting: drift_angle gives a counter-steer pull on top, and the cornering weight is held at its peak so
    //   the wheel never goes light in a slide; a kick as the drift starts and a buzz while it lasts;
    // - surfaces: sand (each wheel's ground, from its "suspension raycast" FSM) and cobblestones (the track's
    //   stone-textured road meshes) give a buzz, a judder and knocks;
    // - hits: the game's "crash" FSM (crashing) and very sudden changes of velocity; a rumble while scraping.
    // Forces below are + = pull right.
    public static class FfbEnhanced
    {
        // ---- F1 > Controls > Wheel, under the force feedback settings ----
        public static void Draw(float s, GUIStyle header, GUIStyle label, GUIStyle small, GUIStyle button, GUIStyle on)
        {
            bool enhanced = Settings.FfbEnhanced;
            if (Wheel.ToggleRow(L.T("Retour de force ENHANCED"), ref enhanced, label, button, on, s)) Settings.FfbEnhanced = enhanced;
            if (!enhanced) return;
            GUILayout.Label(L.T("ENHANCED (style Scud Race) : le volant s'alourdit en virage et reste lourd en dérapage. Force générale règle tout ; Rappel au centre règle le premier et le dernier curseur, Glisse et chocs les autres."), small);
            Settings.FfbAlign = Row(L.T("Poids en virage"), L.T("Rappel qui ramène le volant au centre, croissant avec la force du virage."), Settings.FfbAlign, s, label, small);
            Settings.FfbDrift = Row(L.T("Contre-braquage en dérapage"), L.T("En dérapage, une traction vers le contre-braquage qui croît avec l'angle de glisse, en plus du poids en virage."), Settings.FfbDrift, s, label, small);
            Settings.FfbBuzz = Row(L.T("Vibration en dérapage"), L.T("Vibration pendant les dérapages : plus forte avec l'accélérateur, plus aiguë avec la vitesse."), Settings.FfbBuzz, s, label, small);
            Settings.FfbHits = Row(L.T("Chocs"), L.T("Secousse quand la voiture touche un mur ou une autre voiture, dans le sens où elle est poussée."), Settings.FfbHits, s, label, small);
            Settings.FfbScrape = Row(L.T("Frottement"), L.T("Grondement en frottant contre un mur ou une autre voiture."), Settings.FfbScrape, s, label, small);
            Settings.FfbSand = Row(L.T("Sable"), L.T("Vibration quand les roues roulent dans le sable hors de la route, plus forte avec la vitesse, et une traction du côté du sable."), Settings.FfbSand, s, label, small);
            Settings.FfbCobbles = Row(L.T("Pavés"), L.T("Fines trépidations sur les pavés, avec un coup de temps en temps quand une roue heurte une pierre."), Settings.FfbCobbles, s, label, small);
            Settings.FfbCentre = Row(L.T("Ressort central"), L.T("Part gardée du ressort d'origine qui se raidit avec la vitesse : du poids en ligne droite."), Settings.FfbCentre, s, label, small);
        }

        // 0 to 200 %, by steps of 5 %.
        static float Row(string name, string help, float v, float s, GUIStyle label, GUIStyle small)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(name, label, GUILayout.Height(34 * s), GUILayout.Width(300 * s));
            float n = Mathf.Round(GUILayout.HorizontalSlider(v, 0f, 2f, GUILayout.Height(34 * s)) * 20f) / 20f;
            GUILayout.Label(Mathf.RoundToInt(n * 100f) + " %", label, GUILayout.Width(80 * s));
            GUILayout.EndHorizontal();
            GUILayout.Label(help, small);
            return n;
        }

        // ---- the car's PlayMaker variables, read by reflection ----
        static Rigidbody? car;
        static object? angleVar, crashVar, accelVar;
        static PropertyInfo? angleVal, crashVal, accelVal;

        static object? FsmVar(GameObject go, string fsmName, string kind, string name)
        {
            foreach (var mb in go.GetComponents<MonoBehaviour>())
            {
                if (mb == null || mb.GetType().Name != "PlayMakerFSM") continue;
                if (mb.GetType().GetProperty("FsmName")?.GetValue(mb, null) as string != fsmName) continue;
                var vars = mb.GetType().GetProperty("FsmVariables")?.GetValue(mb, null);
                return vars?.GetType().GetMethod(kind, new[] { typeof(string) })?.Invoke(vars, new object[] { name });
            }
            return null;
        }

        static void Resolve(Rigidbody rb)
        {
            if (rb == car) return;
            car = rb; angleVar = crashVar = accelVar = null; angleVal = crashVal = accelVal = null;
            try
            {
                angleVar = FsmVar(rb.gameObject, "car body drift angle", "GetFsmFloat", "drift_angle");
                crashVar = FsmVar(rb.gameObject, "crash", "GetFsmBool", "crashing");
                accelVar = FsmVar(rb.gameObject, "INPUT", "GetFsmFloat", "accelerate");
                angleVal = angleVar?.GetType().GetProperty("Value");
                crashVal = crashVar?.GetType().GetProperty("Value");
                accelVal = accelVar?.GetType().GetProperty("Value");
            }
            catch (Exception e) { Debug.Log("[RaceBoot] FFB ENHANCED: FSM lookup " + e.Message); }
            Debug.Log("[RaceBoot] FFB ENHANCED: car found, drift angle " + (angleVar != null) + ", crash " + (crashVar != null));
        }

        static T Read<T>(object? v, PropertyInfo? p, T fallback)
        {
            try { if (v != null && p != null) return (T)p.GetValue(v, null); } catch { }
            return fallback;
        }

        // ---- the ground under each wheel: the "suspension raycast" FSM's ground_mat_FL/FR/RL/RR, the ground object
        // the wheel's ray hits (Road_Collision, Sand_Collision, ...) ----
        static float groundRetry; static Rigidbody? groundCar; static HutongGames.PlayMaker.FsmGameObject?[] groundMat = new HutongGames.PlayMaker.FsmGameObject?[4];
        static readonly string[] wheelKeys = { "FL", "FR", "RL", "RR" };
        static void FindGround(Rigidbody rb) {
          if (rb == groundCar && (groundMat[0] != null || Time.unscaledTime < groundRetry)) return;
          groundCar = rb; groundRetry = Time.unscaledTime + 1f; for (int i = 0; i < 4; i++) groundMat[i] = null;
          foreach (var f in rb.GetComponentsInChildren<PlayMakerFSM>(true)) {
            if (f.FsmName != "suspension raycast") continue;
            foreach (var v in f.FsmVariables.GameObjectVariables)
              for (int i = 0; i < 4; i++)
                if (v != null && v.Name == "ground_mat_" + wheelKeys[i]) groundMat[i] = v;
          }
          if (groundMat[0] != null) Debug.Log("[FfbEnhanced] wheel ground found: " + (groundMat[0] != null) + " " + (groundMat[1] != null) + " " + (groundMat[2] != null) + " " + (groundMat[3] != null));
        }
        static readonly System.Collections.Generic.HashSet<string> groundsSeen = new System.Collections.Generic.HashSet<string>();
        static string GroundName(int i) {
          var v = groundMat[i]; var n = v != null && v.Value != null ? v.Value.name : "";
          if (Settings.FfbDebug && n != "" && groundsSeen.Add(n)) Debug.Log("[FfbEnhanced] new ground under the wheels: " + n);
          return n;
        }
        static bool Has(string n, params string[] keys) {
          foreach (var k in keys) if (n.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
          return false;
        }
        static bool OnSand(int i) { return Has(GroundName(i), "Sand", "Dirt", "Grass", "Gravel"); }
        // Cobblestones: the game's ground is Road_Collision there too, so they are found from the track's look: the
        // triangles of the visible road meshes drawn with a stone material (Road_Tile_Stone_02, RoadSideStone_01), in a
        // 2D grid of 4 m cells; a wheel is on cobbles when it is over one of them (within 3 m in height).
        static Rigidbody? cobbleCar;
        static System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<Vector3[]>> cobbleGrid =
          new System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<Vector3[]>>();
        static Transform?[] wheelT = new Transform?[4];
        static long Cell(float x, float z) { return ((long)Mathf.FloorToInt(x / 4f) << 32) ^ (uint)Mathf.FloorToInt(z / 4f); }
        static void MapCobbles(Rigidbody rb) {
          if (rb == cobbleCar) return;
          cobbleCar = rb; cobbleGrid.Clear();
          var keys = new[] { "FL", "FR", "RL", "RR" };
          foreach (var t in rb.GetComponentsInChildren<Transform>(true))
            for (int i = 0; i < 4; i++)
              if (wheelT[i] == null || wheelT[i]!.root != rb.transform.root) { if (t.name == "wheel_" + keys[i] + "_pivot" || t.name == "wheel_" + keys[i]) wheelT[i] = t; }
          int tris = 0; string log = "";
          try {
            foreach (var r in UnityEngine.Object.FindObjectsOfType<MeshRenderer>()) {
              if (r == null) continue;
              var mats = r.sharedMaterials; var mf = r.GetComponent<MeshFilter>(); if (mf == null || mf.sharedMesh == null) continue;
              for (int sm = 0; sm < mats.Length; sm++) {
                var m = mats[sm]; if (m == null) continue;
                if (!m.name.StartsWith("Road_Tile_Stone") && !m.name.StartsWith("RoadSideStone")) continue;
                var mesh = mf.sharedMesh;
                // Static scenery is merged into one combined mesh already in world space; this renderer's part starts at
                // its subMeshStartIndex.
                bool batched = r.isPartOfStaticBatch; int smi = batched ? r.subMeshStartIndex + sm : sm;
                var MW = batched ? Matrix4x4.identity : r.transform.localToWorldMatrix;
                if (!mesh.isReadable) { log += " " + r.name + "/" + m.name + (batched ? " (batched, submesh " + smi + ")" : "") + " (from the GPU)"; ReadBack(mesh, smi, MW, r.name); continue; }
                if (smi >= mesh.subMeshCount) continue;
                var v = mesh.vertices; var idx = mesh.GetTriangles(smi); var M = MW; int n0 = tris;
                for (int k = 0; k + 2 < idx.Length; k += 3) {
                  var tri = new[] { M.MultiplyPoint3x4(v[idx[k]]), M.MultiplyPoint3x4(v[idx[k + 1]]), M.MultiplyPoint3x4(v[idx[k + 2]]) };
                  float x0 = Mathf.Min(tri[0].x, Mathf.Min(tri[1].x, tri[2].x)), x1 = Mathf.Max(tri[0].x, Mathf.Max(tri[1].x, tri[2].x));
                  float z0 = Mathf.Min(tri[0].z, Mathf.Min(tri[1].z, tri[2].z)), z1 = Mathf.Max(tri[0].z, Mathf.Max(tri[1].z, tri[2].z));
                  for (int cx = Mathf.FloorToInt(x0 / 4f); cx <= Mathf.FloorToInt(x1 / 4f); cx++)
                    for (int cz = Mathf.FloorToInt(z0 / 4f); cz <= Mathf.FloorToInt(z1 / 4f); cz++) {
                      long key = ((long)cx << 32) ^ (uint)cz; System.Collections.Generic.List<Vector3[]> list;
                      if (!cobbleGrid.TryGetValue(key, out list)) cobbleGrid[key] = list = new System.Collections.Generic.List<Vector3[]>();
                      list.Add(tri);
                    }
                  tris++;
                }
                log += " " + r.name + "/" + m.name + " " + (tris - n0) + " triangles";
              }
            }
          } catch (Exception e) { log += " error " + e.Message; }
          Debug.Log("[FfbEnhanced] cobblestones:" + log + "; wheels " + (wheelT[0] != null) + " " + (wheelT[1] != null) + " " + (wheelT[2] != null) + " " + (wheelT[3] != null));
        }
        static void AddTri(Vector3[] tri) {
          float x0 = Mathf.Min(tri[0].x, Mathf.Min(tri[1].x, tri[2].x)), x1 = Mathf.Max(tri[0].x, Mathf.Max(tri[1].x, tri[2].x));
          float z0 = Mathf.Min(tri[0].z, Mathf.Min(tri[1].z, tri[2].z)), z1 = Mathf.Max(tri[0].z, Mathf.Max(tri[1].z, tri[2].z));
          for (int cx = Mathf.FloorToInt(x0 / 4f); cx <= Mathf.FloorToInt(x1 / 4f); cx++)
            for (int cz = Mathf.FloorToInt(z0 / 4f); cz <= Mathf.FloorToInt(z1 / 4f); cz++) {
              long key = ((long)cx << 32) ^ (uint)cz; System.Collections.Generic.List<Vector3[]> list;
              if (!cobbleGrid.TryGetValue(key, out list)) cobbleGrid[key] = list = new System.Collections.Generic.List<Vector3[]>();
              list.Add(tri);
            }
        }
        // A mesh the game keeps on the GPU only: its vertex and index buffers copied back (Unity's AsyncGPUReadback).
        static void ReadBack(Mesh mesh, int sm, Matrix4x4 M, string name) {
          try {
            if (!mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Position)) return;
            int stream = mesh.GetVertexAttributeStream(UnityEngine.Rendering.VertexAttribute.Position);
            int offset = mesh.GetVertexAttributeOffset(UnityEngine.Rendering.VertexAttribute.Position);
            if (mesh.GetVertexAttributeFormat(UnityEngine.Rendering.VertexAttribute.Position) != UnityEngine.Rendering.VertexAttributeFormat.Float32) { Debug.Log("[FfbEnhanced] cobblestones " + name + ": positions not float"); return; }
            int stride = mesh.GetVertexBufferStride(stream);
            var desc = mesh.GetSubMesh(sm); bool i32 = mesh.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32;
            var vb = mesh.GetVertexBuffer(stream); var ib = mesh.GetIndexBuffer();
            byte[]? vdata = null, idata = null;
            System.Action done = () => {
              if (vdata == null || idata == null) return;
              int added = 0; var lo = new Vector3(1e9f, 1e9f, 1e9f); var hi = -lo;
              for (int k = 0; k + 2 < desc.indexCount; k += 3) {
                var tri = new Vector3[3];
                for (int c = 0; c < 3; c++) {
                  int at = desc.indexStart + k + c;
                  int vi = (i32 ? BitConverter.ToInt32(idata, at * 4) : BitConverter.ToUInt16(idata, at * 2)) + desc.baseVertex;
                  int o = vi * stride + offset; if (o + 12 > vdata.Length) return;
                  tri[c] = M.MultiplyPoint3x4(new Vector3(BitConverter.ToSingle(vdata, o), BitConverter.ToSingle(vdata, o + 4), BitConverter.ToSingle(vdata, o + 8)));
                }
                AddTri(tri); added++; foreach (var q in tri) { lo = Vector3.Min(lo, q); hi = Vector3.Max(hi, q); }
              }
              Debug.Log("[FfbEnhanced] cobblestones " + name + ": " + added + " triangles read from the GPU, from " + lo + " to " + hi);
            };
            UnityEngine.Rendering.AsyncGPUReadback.Request(vb, req => {
              if (req.hasError) Debug.Log("[FfbEnhanced] cobblestones " + name + ": vertex readback failed");
              else { vdata = req.GetData<byte>().ToArray(); done(); }
              vb.Dispose();
            });
            UnityEngine.Rendering.AsyncGPUReadback.Request(ib, req => {
              if (req.hasError) Debug.Log("[FfbEnhanced] cobblestones " + name + ": index readback failed");
              else { idata = req.GetData<byte>().ToArray(); done(); }
              ib.Dispose();
            });
          } catch (Exception e) { Debug.Log("[FfbEnhanced] cobblestones " + name + ": " + e.Message); }
        }
        static bool[] wasOnCobbles = new bool[4];
        static bool OnCobbles(int i) {
          var t = wheelT[i]; if (t == null) return false;
          var p = t.position; System.Collections.Generic.List<Vector3[]> list; bool on = false;
          if (cobbleGrid.TryGetValue(Cell(p.x, p.z), out list))
            foreach (var tri in list) {
              float d = (tri[1].z - tri[2].z) * (tri[0].x - tri[2].x) + (tri[2].x - tri[1].x) * (tri[0].z - tri[2].z); if (Mathf.Abs(d) < 1e-6f) continue;
              float a = ((tri[1].z - tri[2].z) * (p.x - tri[2].x) + (tri[2].x - tri[1].x) * (p.z - tri[2].z)) / d;
              float b = ((tri[2].z - tri[0].z) * (p.x - tri[2].x) + (tri[0].x - tri[2].x) * (p.z - tri[2].z)) / d;
              if (a < 0f || b < 0f || a + b > 1f) continue;
              float y = a * tri[0].y + b * tri[1].y + (1f - a - b) * tri[2].y;
              if (Mathf.Abs(p.y - y) < 3f) { on = true; break; }
            }
          if (Settings.FfbDebug && on != wasOnCobbles[i] && i < 2) Debug.Log("[FfbEnhanced] wheel " + (i == 0 ? "FL" : "FR") + (on ? " on" : " off") + " cobblestones at " + p.x.ToString("F0") + " " + p.z.ToString("F0"));
          wasOnCobbles[i] = on;
          return on;
        }
        static float cobbleSide = 1f, cobbleFlipAt, cobbleLevel, knockUntil, knockF, nextKnock;
        static float sandSide = 1f, sandFlipAt, sandLevel, sandTug;

        // ---- state ----
        static float buzzSide = 1f, buzzFlipAt, buzzLevel, alignF, peak, kickUntil, kickF, joltUntil, joltF, joltStart, nextLog;
        static float driftChangedAt = -10f;
        static bool wasDrifting, wasCrashing;
        static Vector3 lastV;

        // k: the overall strength; springCoef, damperCoef, magnitude: what Ffb is about to send (DirectInput units).
        public static void Apply(Rigidbody? rb, bool paused, float k, ref int springCoef, ref int damperCoef, ref int magnitude)
        {
            if (!Settings.FfbEnhanced || paused || rb == null || Time.timeScale <= 0f) { buzzLevel = 0f; return; }
            Resolve(rb);
            float dt = Mathf.Max(Time.deltaTime, 1e-3f), now = Time.unscaledTime;
            float centering = Settings.FfbCentering, effects = Settings.FfbEffects;

            var v = rb.linearVelocity;
            float ms = new Vector3(v.x, 0f, v.z).magnitude, kmh = ms * 3.6f;
            float lat = rb.angularVelocity.y * ms;              // lateral acceleration, m/s2 (+ = turning right)

            // Cornering weight: pulls back to the centre, grows with the load, saturates (about 1.4 g).
            float target = -(float)Math.Tanh(lat / 14f) * 0.55f * Mathf.Clamp01(kmh / 30f);
            alignF = Mathf.Lerp(alignF, target, 1f - Mathf.Exp(-dt / 0.06f));

            // Drift: a counter-steer pull with the slide angle, the cornering weight held at its peak, an entry kick.
            float angle = Read(angleVar, angleVal, 0f);
            bool drifting = Mathf.Abs(angle) > 3f && kmh > 40f;
            peak = drifting ? Mathf.Max(peak - 0.3f * dt, Mathf.Abs(alignF)) : Mathf.Abs(alignF);
            float weight = drifting ? Mathf.Sign(alignF != 0f ? alignF : -angle) * Mathf.Max(Mathf.Abs(alignF), peak) : alignF;
            float counter = drifting ? -Mathf.Clamp(angle / 25f, -1f, 1f) * 0.5f : 0f;
            if (drifting && !wasDrifting) { kickF = -Mathf.Sign(angle) * 0.35f; kickUntil = now + 0.15f; }
            // The drift code sets the car's velocity and rotation abruptly (entry, exit): not hits.
            if (drifting != wasDrifting) driftChangedAt = now;
            wasDrifting = drifting;
            float kick = now < kickUntil ? kickF : 0f;

            // Drift buzz: stronger with the throttle and the speed, higher pitched with the speed. Played through the
            // constant force, flipping side every half period (a DirectInput sine effect pulsed on a Fanatec wheel).
            float throttle = Mathf.Clamp01(Read(accelVar, accelVal, 0f));
            float speed01 = Mathf.Clamp01(kmh / 400f);
            float buzzTarget = drifting ? Settings.FfbBuzz * effects * (0.3f + 0.7f * throttle) * (0.4f + 0.6f * speed01) * 0.45f : 0f;
            buzzLevel = Mathf.Lerp(buzzLevel, buzzTarget, 1f - Mathf.Exp(-dt / 0.08f));
            float hz = 18f + 22f * speed01;
            if (now >= buzzFlipAt) { buzzSide = -buzzSide; buzzFlipAt = now + 0.5f / hz; }
            float buzzWave = buzzLevel > 0.005f ? buzzSide * buzzLevel : 0f;

            // Hits: the game's crash flag, or (outside a drift) a very sudden change of velocity; the wheel is thrown
            // the way the car is pushed. A rumble while the crash flag stays on (scraping).
            bool crashing = Read(crashVar, crashVal, false);
            var dvLocal = rb.transform.InverseTransformDirection(v - lastV);
            float dv = (v - lastV).magnitude / dt;
            lastV = v;
            bool bigDv = dv > 400f && !drifting && now - driftChangedAt > 0.3f;
            if ((bigDv || (crashing && !wasCrashing)) && now > joltUntil - 0.1f)
            {
                joltF = (dvLocal.x != 0f ? Mathf.Sign(dvLocal.x) : (UnityEngine.Random.value < 0.5f ? -1f : 1f)) * Mathf.Clamp(dv / 600f, 0.4f, 1f);
                joltStart = now; joltUntil = now + 0.22f;
            }
            wasCrashing = crashing;
            float jolt = now < joltUntil ? joltF * (1f - (now - joltStart) / 0.22f) : 0f;
            float rumble = crashing && ms > 5f ? (Mathf.Sin(now * 2f * Mathf.PI * 28f) > 0f ? 0.12f : -0.12f) : 0f;

        // Sand: a buzz while the wheels run in the sand (fronts weigh most), from 10 km/h, full from 120 km/h, rough
        // (its pitch wanders between 22 and 34 Hz), and a tug toward the side whose front wheel is in it.
        FindGround(rb);
        MapCobbles(rb);
        bool fl = OnSand(0), fr = OnSand(1), rl = OnSand(2), rr = OnSand(3);
        float inSand = ((fl ? 0.35f : 0f) + (fr ? 0.35f : 0f) + (rl ? 0.15f : 0f) + (rr ? 0.15f : 0f));
        float sandTarget = inSand * Mathf.Clamp01((kmh - 10f) / 110f) * Settings.FfbSand * effects * 0.35f;
        sandLevel = Mathf.Lerp(sandLevel, sandTarget, 1f - Mathf.Exp(-dt / 0.05f));
        if (now >= sandFlipAt) { sandSide = -sandSide; sandFlipAt = now + 0.5f / UnityEngine.Random.Range(22f, 34f); }
        float sandWave = sandLevel > 0.005f ? sandSide * sandLevel * UnityEngine.Random.Range(0.7f, 1f) : 0f;
        float tugTarget = (fl == fr ? 0f : fr ? 1f : -1f) * 0.15f * Mathf.Clamp01(kmh / 60f) * Settings.FfbSand * effects;
        sandTug = Mathf.Lerp(sandTug, tugTarget, 1f - Mathf.Exp(-dt / 0.1f));

        // Cobblestones: a fine fast judder (40-55 Hz, its pitch rising with the speed) and a knock now and then, as
        // a wheel hits a stone's edge, thrown to that wheel's side; from 10 km/h, full from 100 km/h.
        bool cl = OnCobbles(0), cr = OnCobbles(1), cbl = OnCobbles(2), cbr = OnCobbles(3);
        float onCobbles = (cl ? 0.35f : 0f) + (cr ? 0.35f : 0f) + (cbl ? 0.15f : 0f) + (cbr ? 0.15f : 0f);
        float cobbleSpeed = Mathf.Clamp01((kmh - 10f) / 90f);
        float cobbleTarget = onCobbles * cobbleSpeed * Settings.FfbCobbles * effects * 0.22f;
        cobbleLevel = Mathf.Lerp(cobbleLevel, cobbleTarget, 1f - Mathf.Exp(-dt / 0.04f));
        if (now >= cobbleFlipAt) { cobbleSide = -cobbleSide; cobbleFlipAt = now + 0.5f / (40f + 15f * cobbleSpeed); }
        float cobbleWave = cobbleLevel > 0.005f ? cobbleSide * cobbleLevel : 0f;
        if (onCobbles > 0f && cobbleSpeed > 0f && now >= nextKnock) {
          nextKnock = now + UnityEngine.Random.Range(0.08f, 0.25f) / (0.4f + 0.6f * cobbleSpeed);
          float side = (cl && !cr) ? -1f : (cr && !cl) ? 1f : (UnityEngine.Random.value < 0.5f ? -1f : 1f);
          knockF = side * UnityEngine.Random.Range(0.12f, 0.25f) * cobbleSpeed * Settings.FfbCobbles * effects; knockUntil = now + 0.035f;
        }
        float knock = now < knockUntil ? knockF : 0f;

            float right = weight * Settings.FfbAlign * centering
                + (counter * Settings.FfbDrift + kick * Settings.FfbDrift + jolt * Settings.FfbHits + rumble * Settings.FfbScrape) * effects
                + buzzWave + sandWave + sandTug + cobbleWave + knock;
            right = Mathf.Clamp(right, -1f, 1f);
            // DirectInput's constant force on X: + = pull left (as Ffb's own slide force).
            float di = Settings.FfbInvert ? right : -right;
            magnitude = (int)(di * 10000f * k);
            springCoef = (int)(springCoef * Settings.FfbCentre);
            damperCoef = Math.Max(damperCoef, (int)(10000f * k * 0.08f));

            if (Settings.FfbDebug && now >= nextLog)
            {
                nextLog = now + 1f;
                Debug.Log(string.Format(CultureInfo.InvariantCulture,
                    "[RaceBoot] FFB ENHANCED kmh={0:F0} lat={1:F1} angle={2:F1} crash={3} align={4:F2} weight={5:F2} counter={6:F2} jolt={7:F2} buzz={8:F2} out={9:F2} spring={10}",
                    kmh, lat, angle, crashing, alignF, weight, counter, jolt, buzzLevel, right, springCoef));
            }
        }
    }
}
