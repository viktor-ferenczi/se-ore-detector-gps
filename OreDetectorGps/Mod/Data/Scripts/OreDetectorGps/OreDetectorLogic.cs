using Sandbox.Common.ObjectBuilders;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.ModAPI;
using VRage.ObjectBuilders;

namespace OreDetectorGps
{
    // Hooks every ore detector up to the session component
    [MyEntityComponentDescriptor(typeof(MyObjectBuilder_OreDetector), false)]
    public class OreDetectorLogic : MyGameLogicComponent
    {
        private IMyOreDetector block;

        public override void Init(MyObjectBuilder_EntityBase objectBuilder)
        {
            block = (IMyOreDetector)Entity;
            NeedsUpdate |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
        }

        // After the block's Init, so the game has created the ore detector's own terminal
        // controls and the block has its mod storage
        public override void UpdateOnceBeforeFrame()
        {
            var session = OreGpsSession.Instance;
            if (session == null || block.CubeGrid?.Physics == null)
                return;

            session.Added(block);
        }

        public override void Close()
        {
            OreGpsSession.Instance?.Removed(block);
        }
    }
}
