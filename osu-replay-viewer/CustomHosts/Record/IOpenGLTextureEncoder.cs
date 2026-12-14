namespace osu_replay_renderer_netcore.CustomHosts.Record;

// Encoders that own the render targets for the individual NV12 planes
internal interface IOpenGLPlaneEncoder
{
    void WriteOpenGLPlanes(int sourceTexture, int shaderProgram);
    void ReleaseOpenGLTargets();
}

public interface IOpenGLTextureEncoder
{
    bool AcceptsOpenGLTexture(PixelFormatMode pixelFormat);

    int TextureBufferCount { get; }

    void PrepareOpenGLTexture(int textureId);

    void WriteOpenGLTexture(int textureId, int width, int height, PixelFormatMode pixelFormat);
}
