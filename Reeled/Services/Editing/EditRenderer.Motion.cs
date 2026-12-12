using System.Collections.Immutable;
using Reeled.Models.Editing;
using static Reeled.Services.Editing.MediaProcess;

namespace Reeled.Services.Editing;

public sealed partial class EditRenderer
{
    private sealed class MotionFilter(ImmutableArray<MotionKeyframe> keys, MotionPose fallback, TimeSpan offset)
    {
        public bool ChangesPicture => keys.Length > 1 && keys.Skip(1).Any(key =>
            key.Value with { X = keys[0].Value.X, Y = keys[0].Value.Y } != keys[0].Value);

        private string Expression(Func<MotionPose, double> property, string clock, bool discrete = false)
        {
            if (keys.IsDefaultOrEmpty) return Number(property(fallback));
            string value = Number(property(keys[^1].Value));
            var time = $"({clock}+{Number(offset.TotalSeconds)})";
            for (int i = keys.Length - 2; i >= 0; i--)
            {
                var left = keys[i];
                var right = keys[i + 1];
                double start = property(left.Value);
                double change = property(right.Value) - start;
                var end = Number(right.Time.TotalSeconds);
                if (change == 0 || discrete || left.Easing == KeyframeEasing.Hold)
                {
                    if (value != Number(start)) value = $"if(lt({time},{end}),{Number(start)},{value})";
                    continue;
                }
                var t = $"clip(({time}-{Number(left.Time.TotalSeconds)})/{Number((right.Time - left.Time).TotalSeconds)},0,1)";
                var eased = left.Easing switch
                {
                    KeyframeEasing.EaseIn => $"pow({t},2)",
                    KeyframeEasing.EaseOut => $"(1-pow(1-{t},2))",
                    KeyframeEasing.EaseInOut => $"(pow({t},2)*(3-2*{t}))",
                    _ => t
                };
                value = $"if(lt({time},{end}),{Number(start)}+({Number(change)})*{eased},{value})";
            }
            return value;
        }

        public string Position(string clock, int width, int height) =>
            $"x='(W-w)/2+({Expression(p => p.X, clock)})*{width}':y='(H-h)/2+({Expression(p => p.Y, clock)})*{height}'";

        public string Transform(double reference, int canvasWidth, int canvasHeight, double nominalWidth, double nominalHeight, string label)
        {
            string uniform = Expression(p => p.Scale / reference, "t");
            string x = Expression(p => p.ScaleX, "t"), y = Expression(p => p.ScaleY, "t");
            bool changesSize = uniform.Contains('t') || x.Contains('t') || y.Contains('t');
            int limitX = 8192, limitY = 8192;
            if (changesSize)
            {
                var maxUniform = keys.Max(key => key.Value.Scale) / reference;
                limitX = Even(Math.Min(Math.Min(8192, canvasWidth * 3d),
                    nominalWidth * maxUniform * keys.Max(key => key.Value.ScaleX) + 2));
                limitY = Even(Math.Min(Math.Min(8192, canvasHeight * 3d),
                    nominalHeight * maxUniform * keys.Max(key => key.Value.ScaleY) + 2));
            }
            string filters = uniform == "1" && x == "1" && y == "1" ? ",format=rgba" :
                $",scale=w='max(2,min({limitX},2*round(iw*({uniform})*({x})/2)))':h='max(2,min({limitY},2*round(ih*({uniform})*({y})/2)))':eval=frame:flags=bilinear,setsar=1,format=rgba";
            // Overlay configures its input geometry once. A fixed transparent surface keeps animated dimensions visible.
            if (changesSize)
                filters += $",pad=w={limitX}:h={limitY}:x=(ow-iw)/2:y=(oh-ih)/2:color=black@0:eval=frame";
            if (keys.Any(key => key.Value.FlipX) || (keys.IsEmpty && fallback.FlipX))
                filters += $",hflip=enable='gte({Expression(p => p.FlipX ? 1 : 0, "t", discrete: true)},0.5)'";
            if (keys.Any(key => key.Value.FlipY) || (keys.IsEmpty && fallback.FlipY))
                filters += $",vflip=enable='gte({Expression(p => p.FlipY ? 1 : 0, "t", discrete: true)},0.5)'";
            string rotation = Expression(p => p.Rotation, "t");
            if (rotation.Contains('t'))
            {
                var lowest = keys.Min(key => key.Value.Rotation);
                var highest = keys.Max(key => key.Value.Rotation);
                var sine = highest - lowest >= 180 || Math.Ceiling((lowest - 90) / 180) <= Math.Floor((highest - 90) / 180)
                    ? 1 : Math.Max(Math.Abs(Math.Sin(lowest * Math.PI / 180)), Math.Abs(Math.Sin(highest * Math.PI / 180)));
                filters += $",rotate=a='({rotation})*PI/180':ow='2*ceil(min(hypot(iw,ih),iw+ih*{Number(sine)})/2)':" +
                    $"oh='2*ceil(min(hypot(iw,ih),ih+iw*{Number(sine)})/2)':c=black@0";
            }
            else if (rotation != "0")
                filters += Rotate(Parse(rotation));
            string opacity = Expression(p => p.Opacity, "T");
            if (opacity != "1")
                filters += opacity.Contains('T') ? $",split[{label}color][{label}mask];[{label}mask]alphaextract," +
                    $"geq=lum='lum(X,Y)*if(eq(X,0),st(0,{opacity}),ld(0))':interpolation=nearest[{label}alpha];" +
                    $"[{label}color][{label}alpha]alphamerge" :
                    $",colorchannelmixer=aa={opacity}";
            return filters;
        }
    }
}
