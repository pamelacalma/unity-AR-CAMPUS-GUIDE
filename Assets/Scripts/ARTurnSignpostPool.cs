using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Manages pooled world-space 3D AR turn signposts placed at upcoming hallway
/// corners and floor transitions along the active NavMesh path.
/// </summary>
public class ARTurnSignpostPool
{
    private class SignpostSlot
    {
        public GameObject root;
        public Transform cardRoot;
        public Transform stemTransform;
        public Material plateMaterial;
        public Material accentMaterial;
        public Material stemMaterial;
        public TextMeshPro tmp;
    }

    private readonly List<SignpostSlot> pool = new List<SignpostSlot>();
    private Scene targetScene;
    private Shader fallbackShader;
    private Color standardAccent = new Color(0f, 0.95f, 1f, 0.96f);
    private Color pwdAccent = new Color(0.22f, 0.96f, 0.52f, 0.96f);
    private Color floorAccent = new Color(0.98f, 0.68f, 0.16f, 0.96f);
    private bool configured;

    private static Mesh cachedQuadMesh;

    private static readonly Color StandardPlateColor = new Color(0.06f, 0.14f, 0.12f, 0.90f);
    private static readonly Color PwdPlateColor = new Color(0.07f, 0.22f, 0.12f, 0.92f);

    public void Configure(
        Scene scene,
        Color standardAccentColor,
        Color pwdAccentColor,
        Color floorAccentColor,
        Shader shaderFallback = null)
    {
        targetScene = scene;
        standardAccent = standardAccentColor;
        pwdAccent = pwdAccentColor;
        floorAccent = floorAccentColor;
        fallbackShader = shaderFallback;
        configured = true;
    }

    public void UpdateSignposts(
        IReadOnlyList<NavManeuverStep> steps,
        Vector3 userPosition,
        bool pwdMode,
        float signpostHeight,
        float maxVisibleDistance,
        float minShowDistance,
        float timeSeconds)
    {
        if (!configured || steps == null || steps.Count == 0)
        {
            HideAll();
            return;
        }

        int activeCount = 0;
        for (int i = 0; i < steps.Count; i++)
        {
            NavManeuverStep step = steps[i];
            if (step.type == NavManeuverType.Straight || step.type == NavManeuverType.Arrive)
                continue;
            if (step.distanceFromUser < minShowDistance || step.distanceFromUser > maxVisibleDistance)
                continue;

            EnsurePoolSize(activeCount + 1);
            SignpostSlot slot = pool[activeCount];
            if (!slot.root.activeSelf)
                slot.root.SetActive(true);

            float bob = Mathf.Sin(timeSeconds * 2.4f + activeCount * 0.9f) * 0.035f;
            float clampedHeight = Mathf.Max(0.75f, signpostHeight);
            Vector3 anchorPos = step.position + Vector3.up * (clampedHeight + bob);
            slot.root.transform.position = anchorPos;

            Vector3 toSign = anchorPos - userPosition;
            toSign.y = 0f;
            if (toSign.sqrMagnitude > 1e-4f)
                slot.root.transform.rotation = Quaternion.LookRotation(toSign.normalized, Vector3.up);

            float distToUser = Vector3.Distance(
                new Vector3(userPosition.x, step.position.y, userPosition.z),
                step.position);
            float scale = Mathf.Clamp(0.85f + distToUser * 0.02f, 0.85f, 1.35f);
            slot.cardRoot.localScale = Vector3.one * scale;

            // Keep stem reaching from bottom of card (~0.21 * scale below card center) down to near the floor
            float cardBottomY = anchorPos.y - 0.21f * scale;
            float floorY = step.position.y + 0.04f;
            float stemHeight = Mathf.Max(0.15f, cardBottomY - floorY);
            slot.stemTransform.position = new Vector3(anchorPos.x, floorY + stemHeight * 0.5f, anchorPos.z);
            slot.stemTransform.localScale = new Vector3(0.025f, stemHeight, 1f);

            bool isFloorStep = step.type == NavManeuverType.FloorUp || step.type == NavManeuverType.FloorDown;
            Color plateCol = pwdMode ? PwdPlateColor : StandardPlateColor;
            Color accentCol = isFloorStep ? floorAccent : (pwdMode ? pwdAccent : standardAccent);

            PathArrowPool.ApplyMaterialColor(slot.plateMaterial, plateCol);
            PathArrowPool.ApplyMaterialColor(slot.accentMaterial, accentCol);
            PathArrowPool.ApplyMaterialColor(slot.stemMaterial, new Color(accentCol.r, accentCol.g, accentCol.b, 0.72f));

            if (slot.tmp != null)
            {
                string title = FormatManeuverTitle(step.type, pwdMode);
                string distLine = step.distanceFromUser < 2.0f
                    ? "Here"
                    : $"in {Mathf.RoundToInt(step.distanceFromUser)} m";
                slot.tmp.text = $"<b>{title}</b>\n<size=68%><color=#D7F5EA>{distLine}</color></size>";
            }

            activeCount++;
        }

        for (int i = activeCount; i < pool.Count; i++)
        {
            if (pool[i].root != null && pool[i].root.activeSelf)
                pool[i].root.SetActive(false);
        }
    }

    public void HideAll()
    {
        for (int i = 0; i < pool.Count; i++)
        {
            if (pool[i].root != null && pool[i].root.activeSelf)
                pool[i].root.SetActive(false);
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < pool.Count; i++)
        {
            if (pool[i].root != null)
                Object.Destroy(pool[i].root);
            if (pool[i].plateMaterial != null)
                Object.Destroy(pool[i].plateMaterial);
            if (pool[i].accentMaterial != null)
                Object.Destroy(pool[i].accentMaterial);
            if (pool[i].stemMaterial != null)
                Object.Destroy(pool[i].stemMaterial);
        }
        pool.Clear();
        configured = false;
    }

    private void EnsurePoolSize(int needed)
    {
        while (pool.Count < needed)
            pool.Add(CreateSlot(pool.Count));
    }

    private SignpostSlot CreateSlot(int index)
    {
        var rootGo = new GameObject($"ARTurnSignpost_{index}");
        if (targetScene.IsValid())
            SceneManager.MoveGameObjectToScene(rootGo, targetScene);

        var cardGo = new GameObject("Card");
        cardGo.transform.SetParent(rootGo.transform, false);

        Mesh quad = GetOrCreateQuadMesh();

        // Backing plate
        var plateGo = new GameObject("BackPlate");
        plateGo.transform.SetParent(cardGo.transform, false);
        plateGo.transform.localPosition = new Vector3(0f, 0f, 0.01f);
        plateGo.transform.localScale = new Vector3(0.92f, 0.42f, 1f);
        plateGo.AddComponent<MeshFilter>().sharedMesh = quad;
        var plateMr = plateGo.AddComponent<MeshRenderer>();
        Material plateMat = PathArrowPool.CreateUnlitMaterial(null, StandardPlateColor, fallbackShader);
        plateMr.sharedMaterial = plateMat;
        plateMr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        plateMr.receiveShadows = false;

        // Top accent bar
        var accentGo = new GameObject("AccentBar");
        accentGo.transform.SetParent(cardGo.transform, false);
        accentGo.transform.localPosition = new Vector3(0f, 0.185f, 0.004f);
        accentGo.transform.localScale = new Vector3(0.92f, 0.055f, 1f);
        accentGo.AddComponent<MeshFilter>().sharedMesh = quad;
        var accentMr = accentGo.AddComponent<MeshRenderer>();
        Material accentMat = PathArrowPool.CreateUnlitMaterial(null, standardAccent, fallbackShader);
        accentMr.sharedMaterial = accentMat;
        accentMr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        accentMr.receiveShadows = false;

        // Vertical anchor stem connecting card down to floor corner
        var stemGo = new GameObject("AnchorStem");
        stemGo.transform.SetParent(rootGo.transform, false);
        stemGo.AddComponent<MeshFilter>().sharedMesh = quad;
        var stemMr = stemGo.AddComponent<MeshRenderer>();
        Material stemMat = PathArrowPool.CreateUnlitMaterial(null, standardAccent, fallbackShader);
        stemMr.sharedMaterial = stemMat;
        stemMr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        stemMr.receiveShadows = false;

        // World-space TextMeshPro label
        var textGo = new GameObject("LabelTMP");
        textGo.transform.SetParent(cardGo.transform, false);
        textGo.transform.localPosition = new Vector3(0f, -0.02f, -0.015f);

        var tmp = textGo.AddComponent<TextMeshPro>();
        tmp.text = "";
        tmp.fontSize = 1.45f;
        tmp.alignment = TextAlignmentOptions.Center;
        tmp.color = Color.white;
        tmp.textWrappingMode = TextWrappingModes.NoWrap;
        tmp.enableAutoSizing = true;
        tmp.fontSizeMin = 0.85f;
        tmp.fontSizeMax = 1.55f;
        tmp.rectTransform.sizeDelta = new Vector2(0.86f, 0.34f);

        rootGo.SetActive(false);

        return new SignpostSlot
        {
            root = rootGo,
            cardRoot = cardGo.transform,
            stemTransform = stemGo.transform,
            plateMaterial = plateMat,
            accentMaterial = accentMat,
            stemMaterial = stemMat,
            tmp = tmp
        };
    }

    private static string FormatManeuverTitle(NavManeuverType type, bool pwdMode)
    {
        switch (type)
        {
            case NavManeuverType.SlightLeft:  return "\u2196 Slight Left";
            case NavManeuverType.TurnLeft:    return "\u2190 Turn Left";
            case NavManeuverType.SharpLeft:   return "\u2190 Sharp Left";
            case NavManeuverType.SlightRight: return "\u2197 Slight Right";
            case NavManeuverType.TurnRight:   return "\u2192 Turn Right";
            case NavManeuverType.SharpRight:  return "\u2192 Sharp Right";
            case NavManeuverType.TurnAround:  return "\u21BA Turn Around";
            case NavManeuverType.FloorUp:     return pwdMode ? "\u2191 Go Up (Elevator)" : "\u2191 Go Up (Stairs)";
            case NavManeuverType.FloorDown:   return pwdMode ? "\u2193 Go Down (Elevator)" : "\u2193 Go Down (Stairs)";
            default:                          return "\u2191 Continue";
        }
    }

    private static Mesh GetOrCreateQuadMesh()
    {
        if (cachedQuadMesh != null) return cachedQuadMesh;
        cachedQuadMesh = new Mesh { name = "ARTurnSignpostQuad" };
        cachedQuadMesh.vertices = new[]
        {
            new Vector3(-0.5f, -0.5f, 0f),
            new Vector3( 0.5f, -0.5f, 0f),
            new Vector3( 0.5f,  0.5f, 0f),
            new Vector3(-0.5f,  0.5f, 0f)
        };
        cachedQuadMesh.uv = new[]
        {
            new Vector2(0f, 0f),
            new Vector2(1f, 0f),
            new Vector2(1f, 1f),
            new Vector2(0f, 1f)
        };
        cachedQuadMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
        cachedQuadMesh.RecalculateNormals();
        cachedQuadMesh.RecalculateBounds();
        return cachedQuadMesh;
    }
}
