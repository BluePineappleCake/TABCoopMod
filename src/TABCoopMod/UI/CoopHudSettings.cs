namespace TABCoopMod.UI
{
    public static class CoopHudSettings
    {
        private static readonly float[] Scales = { 0.8f, 0.9f, 1.0f, 1.1f, 1.2f };
        private static int _scaleIndex = 2;

        public static float Scale => Scales[_scaleIndex];

        public static float GetEffectiveUnit()
        {
            float sceneUnit = DXVision.DXScene.Unit > 0f ? DXVision.DXScene.Unit : 1f;
            return sceneUnit * Scale;
        }

        public static void CycleScale()
        {
            _scaleIndex = (_scaleIndex + 1) % Scales.Length;
        }
    }
}
