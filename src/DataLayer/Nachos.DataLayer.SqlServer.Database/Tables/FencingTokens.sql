-- Where lease fencing tokens come from. A token is greater than every token taken before it, so a lease row can be
-- deleted when its lease ends. Rows are spent once read and are pruned. An identity value is never handed out again, after
-- a delete or a rollback; the seed is above any token a lease row counted itself.
CREATE TABLE [dbo].[FencingTokens]
(
    [Id] BIGINT IDENTITY (1099511627776, 1) NOT NULL,

    CONSTRAINT [PK_FencingTokens] PRIMARY KEY CLUSTERED ([Id])
);
