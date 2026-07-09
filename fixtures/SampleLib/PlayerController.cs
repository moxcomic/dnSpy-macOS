namespace Sample.Game;

public class PlayerController
{
    private float _moveSpeed = 5f;

    public float Speed => _moveSpeed;

    public void Move(float axis)
    {
        _moveSpeed += axis;
    }

    public string Describe() => "player-controller-active";
}
