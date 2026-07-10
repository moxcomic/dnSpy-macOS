namespace Sample.Game;

public class PlayerController
{
    private float _moveSpeed = 5f;

    public float Speed => _moveSpeed;

    public void Move(float axis)
    {
        _moveSpeed += axis;
    }

    public void Tick(float dt) => Move(dt);

    public string Describe() => "player-controller-active";
}
