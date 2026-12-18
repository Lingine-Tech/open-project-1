// This code is an adaptation of the open-source work by Alexander Ameye
// From a tutorial originally posted here:
// https://alexanderameye.github.io/outlineshader
// Code also available on his Gist account
// https://gist.github.com/AlexanderAmeye

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Experimental.Rendering;

public class DepthNormalsFeature : ScriptableRendererFeature
{
    class DepthNormalsPass : ScriptableRenderPass
    {
        class PassData
        {
            public RendererListHandle renderers;
        }

        public Material material;

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
        {
            var rendering = frameData.Get<UniversalRenderingData>();
            var camera = frameData.Get<UniversalCameraData>();
            var lights = frameData.Get<UniversalLightData>();
            var drawing = RenderingUtils.CreateDrawingSettings(new ShaderTagId("DepthOnly"), rendering,
                camera, lights, camera.defaultOpaqueSortFlags);
            drawing.overrideMaterial = material;
            drawing.perObjectData = PerObjectData.None;
            var filtering = new FilteringSettings(RenderQueueRange.opaque);
            var renderers = graph.CreateRendererList(new RendererListParams(rendering.cullResults, drawing, filtering));

            var descriptor = camera.cameraTargetDescriptor;
            descriptor.msaaSamples = 1;
            descriptor.depthStencilFormat = GraphicsFormat.None;
            descriptor.colorFormat = RenderTextureFormat.ARGB32;
            var color = UniversalRenderer.CreateRenderGraphTexture(graph, descriptor, "_CameraDepthNormalsTexture", true);
            descriptor.graphicsFormat = GraphicsFormat.None;
            descriptor.depthBufferBits = 32;
            var depth = UniversalRenderer.CreateRenderGraphTexture(graph, descriptor, "DepthNormalsDepth", true);

            using var builder = graph.AddRasterRenderPass<PassData>("DepthNormals Prepass", out var data);
            data.renderers = renderers;
            builder.UseRendererList(renderers);
            builder.SetRenderAttachment(color, 0);
            builder.SetRenderAttachmentDepth(depth);
            builder.SetGlobalTextureAfterPass(color, Shader.PropertyToID("_CameraDepthNormalsTexture"));
            builder.SetRenderFunc((PassData pass, RasterGraphContext context) => context.cmd.DrawRendererList(pass.renderers));
        }
    }

    DepthNormalsPass pass;

    public override void Create()
    {
        pass ??= new DepthNormalsPass { renderPassEvent = RenderPassEvent.AfterRenderingPrePasses };
        if (pass.material == null)
            pass.material = CoreUtils.CreateEngineMaterial("Hidden/Internal-DepthNormalsTexture");
    }

    protected override void Dispose(bool disposing) => CoreUtils.Destroy(pass?.material);

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData) => renderer.EnqueuePass(pass);
}
